using System.Collections.Concurrent;
using System.Data;
using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Server.Sync;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Machines;

public sealed class MachineHandshakeService
{
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan VerificationLifetime = TimeSpan.FromHours(8);

    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly IMachineKeyProvider _keyProvider;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<Guid, PendingChallenge> _challenges = [];

    public MachineHandshakeService(
        string connectionString,
        IMachineKeyProvider keyProvider,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _keyProvider = keyProvider ?? throw new ArgumentNullException(nameof(keyProvider));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
    }

    public async Task<SessionResult<MachineHandshakeChallenge>> BeginAsync(
        string? machineName,
        CancellationToken cancellationToken = default)
    {
        string normalizedName = machineName?.Trim() ?? string.Empty;
        if (normalizedName.Length is 0 or > 50 ||
            !_keyProvider.TryGetKey(normalizedName, out _))
        {
            return RejectedChallenge();
        }

        await using var db = new NetCafeDbContext(_options);
        Computer? computer = await db.Computers
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.Name == normalizedName,
                cancellationToken);
        if (computer is null)
        {
            return RejectedChallenge();
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        var challenge = new MachineHandshakeChallenge(
            Guid.NewGuid(),
            computer.Name,
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            now.Add(ChallengeLifetime));
        _challenges[challenge.ChallengeId] = new PendingChallenge(
            computer.Id,
            challenge);
        RemoveExpired(now);
        return SessionResult<MachineHandshakeChallenge>.Success(
            challenge,
            "Đã tạo thử thách xác thực máy trạm.");
    }

    public async Task<SessionResult<VerifiedMachine>> CompleteAsync(
        Guid challengeId,
        string? proofBase64,
        string? remoteIpAddress,
        CancellationToken cancellationToken = default,
        string? programVersion = null)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (!_challenges.TryRemove(challengeId, out PendingChallenge? pending) ||
            pending.Challenge.ExpiresAt <= now ||
            !_keyProvider.TryGetKey(pending.Challenge.MachineName, out byte[] key))
        {
            return RejectedMachine();
        }

        bool validProof;
        try
        {
            validProof = MachineHandshakeProof.VerifyBase64(
                key,
                pending.Challenge,
                proofBase64);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        if (!validProof)
        {
            return RejectedMachine();
        }

        // The challenge is single-use, so only the database part may run again.
        string? normalizedIp = NormalizeIp(remoteIpAddress);
        return await SqlConcurrency.RetryAsync(
            () => RecordVerifiedMachineAsync(
                pending.ComputerId,
                normalizedIp,
                programVersion,
                now,
                cancellationToken),
            cancellationToken);
    }

    private async Task<SessionResult<VerifiedMachine>> RecordVerifiedMachineAsync(
        int computerId,
        string? normalizedIp,
        string? programVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await SqlConcurrency.LockComputerAsync(db, computerId, cancellationToken);

        Computer? computer = await db.Computers.SingleOrDefaultAsync(
            row => row.Id == computerId,
            cancellationToken);
        if (computer is null || computer.KeyRevokedAtUtc is not null)
        {
            return RejectedMachine();
        }

        string? originalIp = computer.IpAddress;
        string? assignableIp = normalizedIp;
        bool isLoopback = assignableIp is not null &&
                          IPAddress.TryParse(assignableIp, out IPAddress? parsedLoopback) &&
                          IPAddress.IsLoopback(parsedLoopback);
        if (assignableIp is not null)
        {
            Computer? ipHolder = await db.Computers.SingleOrDefaultAsync(
                row => row.Id != computer.Id && row.IpAddress == assignableIp,
                cancellationToken);
            if (ipHolder is not null)
            {
                if (!isLoopback && ipHolder.Status == ComputerStatuses.Disconnected)
                {
                    // DHCP reassigned an offline workstation's LAN IP to this machine.
                    ipHolder.IpAddress = null;
                    await db.SaveChangesAsync(cancellationToken);
                }
                else
                {
                    // Multiple local client windows sharing 127.0.0.1 or NAT address.
                    assignableIp = originalIp;
                }
            }
        }

        bool stateChanged =
            computer.ConnectionStatus != MachineConnectionStatuses.Normal ||
            computer.Status == ComputerStatuses.Disconnected ||
            (assignableIp is not null && computer.IpAddress != assignableIp);

        computer.LastHeartbeatAtUtc = now.UtcDateTime;
        computer.ProgramVersion = programVersion;
        if (assignableIp is not null)
        {
            computer.IpAddress = assignableIp;
        }

        if (computer.Status == ComputerStatuses.Disconnected)
        {
            computer.Status = ComputerStatuses.Available;
        }

        if (stateChanged)
        {
            MachineSyncOutboxRecorder.StageChange(
                db,
                computer,
                now.UtcDateTime,
                eventType: "MachineConnected",
                connectionStatus: MachineConnectionStatuses.Normal);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (!SqlConcurrency.IsLockConflict(ex))
        {
            // Concurrent handshake from another window sharing the same loopback/NAT IP
            // won UX_MAY_TINH_DiaChiIP first; retry without overwriting IpAddress.
            computer.IpAddress = originalIp;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException retryEx) when (!SqlConcurrency.IsLockConflict(retryEx))
            {
                ServerLog.Error("DATABASE_WRITE_FAILED", "Khong luu duoc trang thai may khi xac thuc.", retryEx);
                return RejectedMachine();
            }
        }

        await transaction.CommitAsync(cancellationToken);

        var verified = new VerifiedMachine(
            computer.Id,
            computer.Name,
            now,
            now.Add(VerificationLifetime),
            computer.DeviceType);
        return SessionResult<VerifiedMachine>.Success(
            verified,
            "Máy trạm đã được xác thực.");
    }

    // Locked, Maintenance, and Incident machines may authenticate to preserve the
    // administrative control channel and display fixed maintenance/lock screens.
    // UsageSessionService independently blocks customer sessions unless Available.

    private static string? NormalizeIp(string? remoteIpAddress)
    {
        string normalized = remoteIpAddress?.Trim() ?? string.Empty;
        return normalized.Length is > 0 and <= 45 ? normalized : null;
    }

    private void RemoveExpired(DateTimeOffset now)
    {
        foreach ((Guid id, PendingChallenge challenge) in _challenges)
        {
            if (challenge.Challenge.ExpiresAt <= now)
            {
                _challenges.TryRemove(id, out _);
            }
        }
    }

    private static SessionResult<MachineHandshakeChallenge> RejectedChallenge() =>
        SessionResult<MachineHandshakeChallenge>.Failure(
            "MACHINE_HANDSHAKE_REJECTED",
            "Không thể xác thực máy trạm.");

    private static SessionResult<VerifiedMachine> RejectedMachine() =>
        SessionResult<VerifiedMachine>.Failure(
            "MACHINE_HANDSHAKE_REJECTED",
            "Không thể xác thực máy trạm.");

    private sealed record PendingChallenge(
        int ComputerId,
        MachineHandshakeChallenge Challenge);
}
