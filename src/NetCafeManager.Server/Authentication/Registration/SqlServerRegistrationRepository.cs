using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Shared.Authentication;

namespace NetCafeManager.Server.Authentication.Registration;

/// <summary>
/// Production SQL Server repository implementing transactional registration state
/// transitions serialized across processes via sp_getapplock.
/// Never logs credentials, OTP values, email addresses, or verification proofs.
/// </summary>
public sealed class SqlServerRegistrationRepository : IRegistrationRepository
{
    private const string LockResource = "NetCafeManager:Registration:Global";
    private readonly DbContextOptions<NetCafeDbContext> _options;

    public SqlServerRegistrationRepository(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
    }

    public async Task<T> ExecuteAsync<T>(
        Func<IRegistrationTransaction, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();

        await using var db = new NetCafeDbContext(_options);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        try
        {
            await AcquireRegistrationLockAsync(db, cancellationToken);
            var tx = new SqlRegistrationTransaction(db, transaction);
            T result = await action(tx, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch
            {
                // Disposing the uncommitted transaction guarantees rollback on SQL Server.
            }

            throw;
        }
    }

    private static Task<int> AcquireRegistrationLockAsync(
        NetCafeDbContext db,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @LockResult int;
            EXEC @LockResult = sys.sp_getapplock
                @Resource = {LockResource},
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 10000;
            IF @LockResult < 0
                THROW 51010, N'Cannot acquire registration lock.', 1;
            """, cancellationToken);

    private sealed class SqlRegistrationTransaction(
        NetCafeDbContext db,
        IDbContextTransaction transaction) : IRegistrationTransaction
    {
        public async Task<bool> AccountExistsAsync(
            string username,
            string email,
            CancellationToken cancellationToken)
        {
            string normalizedUser = username?.Trim() ?? string.Empty;
            string normalizedEmail = email?.Trim() ?? string.Empty;
            return await db.Accounts
                .AsNoTracking()
                .AnyAsync(
                    row => row.Username == normalizedUser || row.Email == normalizedEmail,
                    cancellationToken);
        }

        public async Task<RegistrationChallenge?> FindAsync(
            Guid registrationId,
            CancellationToken cancellationToken)
        {
            RegistrationOtp? row = await db.RegistrationOtps
                .AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == registrationId, cancellationToken);
            return row is null ? null : ToDomain(row);
        }

        public async Task<IReadOnlyList<RegistrationChallenge>> FindRecentAsync(
            string username,
            string email,
            DateTimeOffset sinceUtc,
            CancellationToken cancellationToken)
        {
            string normalizedUser = username?.Trim() ?? string.Empty;
            string normalizedEmail = email?.Trim() ?? string.Empty;
            DateTime cutoff = sinceUtc.UtcDateTime;

            List<RegistrationOtp> rows = await db.RegistrationOtps
                .AsNoTracking()
                .Where(row =>
                    row.CreatedAtUtc >= cutoff &&
                    (row.Username == normalizedUser || row.Email == normalizedEmail))
                .OrderByDescending(row => row.CreatedAtUtc)
                .ToListAsync(cancellationToken);

            return rows.Select(ToDomain).ToArray();
        }

        public async Task InvalidateOutstandingAsync(
            string username,
            string email,
            CancellationToken cancellationToken)
        {
            string normalizedUser = username?.Trim() ?? string.Empty;
            string normalizedEmail = email?.Trim() ?? string.Empty;

            List<RegistrationOtp> outstanding = await db.RegistrationOtps
                .Where(row =>
                    !row.IsUsed &&
                    (row.Username == normalizedUser || row.Email == normalizedEmail))
                .ToListAsync(cancellationToken);

            if (outstanding.Count == 0)
            {
                return;
            }

            foreach (RegistrationOtp row in outstanding)
            {
                row.IsUsed = true;
            }

            await db.SaveChangesAsync(cancellationToken);
        }

        public async Task SaveAsync(
            RegistrationChallenge challenge,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(challenge);

            RegistrationOtp? existing = await db.RegistrationOtps
                .SingleOrDefaultAsync(row => row.Id == challenge.Id, cancellationToken);

            if (existing is null)
            {
                db.RegistrationOtps.Add(new RegistrationOtp
                {
                    Id = challenge.Id,
                    FullName = challenge.FullName,
                    Username = challenge.Username,
                    Email = challenge.Email,
                    OtpHashBase64 = challenge.OtpHashBase64,
                    CreatedAtUtc = challenge.CreatedAtUtc.UtcDateTime,
                    ExpiresAtUtc = challenge.ExpiresAtUtc.UtcDateTime,
                    ResendAvailableAtUtc = challenge.ResendAvailableAtUtc.UtcDateTime,
                    FailedAttempts = challenge.FailedAttempts,
                    IsDelivered = challenge.IsDelivered,
                    IsUsed = challenge.IsUsed,
                    VerificationTokenHashBase64 = challenge.VerificationTokenHashBase64
                });
            }
            else
            {
                existing.FullName = challenge.FullName;
                existing.Username = challenge.Username;
                existing.Email = challenge.Email;
                existing.OtpHashBase64 = challenge.OtpHashBase64;
                existing.CreatedAtUtc = challenge.CreatedAtUtc.UtcDateTime;
                existing.ExpiresAtUtc = challenge.ExpiresAtUtc.UtcDateTime;
                existing.ResendAvailableAtUtc = challenge.ResendAvailableAtUtc.UtcDateTime;
                existing.FailedAttempts = challenge.FailedAttempts;
                existing.IsDelivered = challenge.IsDelivered;
                existing.IsUsed = challenge.IsUsed;
                existing.VerificationTokenHashBase64 = challenge.VerificationTokenHashBase64;
            }

            await db.SaveChangesAsync(cancellationToken);
        }

        public async Task<bool> TryCreateClientAsync(
            RegisteredClientAccount account,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(account);
            if (await AccountExistsAsync(account.Username, account.Email, cancellationToken))
            {
                return false;
            }

            const string savepoint = "BeforeCreateRegisteredClient";
            await transaction.CreateSavepointAsync(savepoint, cancellationToken);

            var entity = new Account
            {
                Id = account.Id,
                Username = account.Username,
                FullName = account.FullName,
                Email = account.Email,
                PasswordAlgorithm = account.PasswordHash.Algorithm,
                PasswordIterations = account.PasswordHash.Iterations,
                PasswordSaltBase64 = account.PasswordHash.SaltBase64,
                PasswordHashBase64 = account.PasswordHash.HashBase64,
                Role = nameof(UserRole.Client),
                Balance = 0m,
                IsActive = true,
                EmailVerified = true,
                CreatedAtUtc = account.CreatedAtUtc.UtcDateTime
            };

            db.Accounts.Add(entity);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
            {
                db.Entry(entity).State = EntityState.Detached;
                await transaction.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                return false;
            }
        }

        private static bool IsUniqueConstraintViolation(DbUpdateException exception) =>
            exception.InnerException is SqlException { Number: 2601 or 2627 };

        private static RegistrationChallenge ToDomain(RegistrationOtp row) =>
            new(
                row.Id,
                row.FullName,
                row.Username,
                row.Email,
                row.OtpHashBase64,
                new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAtUtc, DateTimeKind.Utc)),
                new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresAtUtc, DateTimeKind.Utc)),
                new DateTimeOffset(DateTime.SpecifyKind(row.ResendAvailableAtUtc, DateTimeKind.Utc)),
                row.FailedAttempts,
                row.IsDelivered,
                row.IsUsed,
                row.VerificationTokenHashBase64);
    }
}
