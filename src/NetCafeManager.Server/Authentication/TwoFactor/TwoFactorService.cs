using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Shared.Authentication;

namespace NetCafeManager.Server.Authentication.TwoFactor;

public enum SecondFactorResult
{
    Accepted,
    AcceptedRecoveryCode,
    Wrong,

    /// <summary>The right code, but it has already opened something.</summary>
    AlreadyUsed,

    /// <summary>The stored secret belongs to another master secret of the server.</summary>
    Unreadable
}

/// <summary>Stores and checks the second login step of an account.</summary>
public sealed class TwoFactorService
{
    public const int RecoveryCodeCount = 10;
    private const int RecoveryCodeLength = 10;

    // Without I, O, 0 and 1, which are hard to tell apart on paper.
    private const string RecoveryAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly TwoFactorProtector _protector;
    private readonly TimeProvider _clock;

    public TwoFactorService(
        string connectionString,
        TwoFactorProtector protector,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<bool> IsEnabledAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var db = new NetCafeDbContext(_options);
        return await db.AccountTwoFactors.AnyAsync(
            row => row.AccountId == accountId,
            cancellationToken);
    }

    public async Task<TwoFactorStatus> GetStatusAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var db = new NetCafeDbContext(_options);
        var row = await db.AccountTwoFactors
            .AsNoTracking()
            .Where(item => item.AccountId == accountId)
            .Select(item => new
            {
                item.EnabledAtUtc,
                Left = item.RecoveryCodes.Count(code => code.UsedAtUtc == null)
            })
            .SingleOrDefaultAsync(cancellationToken);
        return row is null
            ? new TwoFactorStatus(false, null, 0)
            : new TwoFactorStatus(true, new DateTimeOffset(row.EnabledAtUtc, TimeSpan.Zero), row.Left);
    }

    /// <summary>A code can be accepted once only, also when two connections send it together.</summary>
    public async Task<SecondFactorResult> VerifyAsync(
        Guid accountId,
        string? code,
        CancellationToken cancellationToken = default)
    {
        string text = Normalize(code);
        await using var db = new NetCafeDbContext(_options);
        if (text.Length == RecoveryCodeLength)
        {
            string hash = _protector.HashRecoveryCode(accountId, text);
            DateTime now = _clock.GetUtcNow().UtcDateTime;
            int used = await db.AccountRecoveryCodes
                .Where(item => item.AccountId == accountId &&
                               item.CodeHashBase64 == hash &&
                               item.UsedAtUtc == null)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(item => item.UsedAtUtc, now),
                    cancellationToken);
            return used == 1 ? SecondFactorResult.AcceptedRecoveryCode : SecondFactorResult.Wrong;
        }

        string? sealedSecret = await db.AccountTwoFactors
            .Where(item => item.AccountId == accountId)
            .Select(item => item.ProtectedSecretBase64)
            .SingleOrDefaultAsync(cancellationToken);
        if (sealedSecret is null || text.Length != Totp.Digits)
        {
            return SecondFactorResult.Wrong;
        }

        if (_protector.Open(accountId, sealedSecret) is not { } secret)
        {
            return SecondFactorResult.Unreadable;
        }

        long? step = Totp.FindStep(secret, text, _clock.GetUtcNow());
        CryptographicOperations.ZeroMemory(secret);
        if (step is not { } matched)
        {
            return SecondFactorResult.Wrong;
        }

        int claimed = await db.AccountTwoFactors
            .Where(item => item.AccountId == accountId && item.LastUsedStep < matched)
            .ExecuteUpdateAsync(
                set => set.SetProperty(item => item.LastUsedStep, matched),
                cancellationToken);
        return claimed == 1 ? SecondFactorResult.Accepted : SecondFactorResult.AlreadyUsed;
    }

    /// <param name="usedStep">The step of the code that confirmed the secret; it counts as used.</param>
    /// <returns>The recovery codes, or null when it was already turned on.</returns>
    public async Task<TwoFactorRecoveryCodes?> EnableAsync(
        Guid accountId,
        ReadOnlyMemory<byte> secret,
        long usedStep,
        CancellationToken cancellationToken = default)
    {
        string[] codes = CreateRecoveryCodes();
        var row = new AccountTwoFactor
        {
            AccountId = accountId,
            ProtectedSecretBase64 = _protector.Seal(accountId, secret.Span),
            LastUsedStep = usedStep,
            EnabledAtUtc = _clock.GetUtcNow().UtcDateTime
        };
        AddHashes(row.RecoveryCodes, accountId, codes);

        await using var db = new NetCafeDbContext(_options);
        db.AccountTwoFactors.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException) when (!cancellationToken.IsCancellationRequested)
        {
            // The key is the account: another window was faster, or the write really failed.
            if (!await IsEnabledAsync(accountId, cancellationToken))
            {
                throw;
            }

            return null;
        }

        return Format(codes);
    }

    /// <summary>The old codes stop working. Returns null when two-factor login is off.</summary>
    public async Task<TwoFactorRecoveryCodes?> ReplaceRecoveryCodesAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var db = new NetCafeDbContext(_options);
        AccountTwoFactor? row = await db.AccountTwoFactors
            .Include(item => item.RecoveryCodes)
            .SingleOrDefaultAsync(item => item.AccountId == accountId, cancellationToken);
        if (row is null)
        {
            return null;
        }

        string[] codes = CreateRecoveryCodes();
        row.RecoveryCodes.Clear();
        AddHashes(row.RecoveryCodes, accountId, codes);
        await db.SaveChangesAsync(cancellationToken);
        return Format(codes);
    }

    public async Task<bool> DisableAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var db = new NetCafeDbContext(_options);
        return await db.AccountTwoFactors
            .Where(item => item.AccountId == accountId)
            .ExecuteDeleteAsync(cancellationToken) == 1;
    }

    private void AddHashes(
        ICollection<AccountRecoveryCode> target,
        Guid accountId,
        IEnumerable<string> codes)
    {
        foreach (string code in codes)
        {
            target.Add(new AccountRecoveryCode
            {
                AccountId = accountId,
                CodeHashBase64 = _protector.HashRecoveryCode(accountId, code)
            });
        }
    }

    private static string[] CreateRecoveryCodes()
    {
        var codes = new HashSet<string>(StringComparer.Ordinal);
        while (codes.Count < RecoveryCodeCount)
        {
            codes.Add(RandomNumberGenerator.GetString(RecoveryAlphabet, RecoveryCodeLength));
        }

        return [.. codes];
    }

    private static TwoFactorRecoveryCodes Format(IEnumerable<string> codes) =>
        new([.. codes.Select(code => $"{code[..5]}-{code[5..]}")]);

    // People type "123 456" and "abcde-fghjk".
    private static string Normalize(string? code) =>
        code is null || code.Length > 40
            ? string.Empty
            : string.Concat(code.Where(letter => letter is not (' ' or '-'))).ToUpperInvariant();
}
