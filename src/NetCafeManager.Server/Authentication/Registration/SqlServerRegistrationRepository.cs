using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Security;

namespace NetCafeManager.Server.Authentication.Registration;

/// <summary>
/// SQL Server adapter for the immutable registration contract from PR #49.
/// A transaction-owned application lock serializes registration transitions
/// across Server processes, not merely threads in one process.
/// </summary>
public sealed class SqlServerRegistrationRepository : IRegistrationRepository
{
    private const string RegistrationLockName = "NetCafeManager:Registration:Global";
    private const string CaseInsensitiveCollation = "Latin1_General_100_CI_AS";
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
        await using IDbContextTransaction transaction =
            await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        try
        {
            await AcquireRegistrationLockAsync(db, transaction, cancellationToken);
            var adapter = new RegistrationTransaction(db, transaction);
            T result = await action(adapter, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            try { await transaction.RollbackAsync(CancellationToken.None); }
            catch { /* Preserve the original exception. */ }
            throw;
        }
    }

    private static async Task AcquireRegistrationLockAsync(
        NetCafeDbContext db,
        IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = """
            DECLARE @lockResult int;
            EXEC @lockResult = sys.sp_getapplock
                @Resource = @resource,
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = @lockTimeout,
                @DbPrincipal = 'public';
            SELECT @lockResult;
            """;
        var resource = command.CreateParameter();
        resource.ParameterName = "@resource";
        resource.Value = RegistrationLockName;
        command.Parameters.Add(resource);
        var timeout = command.CreateParameter();
        timeout.ParameterName = "@lockTimeout";
        timeout.Value = 15_000;
        command.Parameters.Add(timeout);

        object? scalar = await command.ExecuteScalarAsync(cancellationToken);
        int result = Convert.ToInt32(scalar, System.Globalization.CultureInfo.InvariantCulture);
        if (result < 0)
            throw new TimeoutException($"Không lấy được khóa SQL đăng ký (sp_getapplock: {result}).");
    }

    private sealed class RegistrationTransaction(
        NetCafeDbContext db,
        IDbContextTransaction transaction) : IRegistrationTransaction
    {
        public Task<bool> AccountExistsAsync(
            string username, string email, CancellationToken cancellationToken)
        {
            string normalizedUsername = username.Trim();
            string normalizedEmail = email.Trim();
            return db.Accounts.AsNoTracking().AnyAsync(account =>
                EF.Functions.Collate(account.Username, CaseInsensitiveCollation) == normalizedUsername ||
                EF.Functions.Collate(account.Email, CaseInsensitiveCollation) == normalizedEmail,
                cancellationToken);
        }

        public async Task<RegistrationChallenge?> FindAsync(
            Guid registrationId, CancellationToken cancellationToken)
        {
            RegistrationChallengeEntity? entity = await db.RegistrationChallenges
                .SingleOrDefaultAsync(item => item.Id == registrationId, cancellationToken);
            return entity is null ? null : ToModel(entity);
        }

        public async Task<IReadOnlyList<RegistrationChallenge>> FindRecentAsync(
            string username, string email, DateTimeOffset sinceUtc,
            CancellationToken cancellationToken)
        {
            string normalizedUsername = username.Trim();
            string normalizedEmail = email.Trim();
            List<RegistrationChallengeEntity> entities = await db.RegistrationChallenges
                .AsNoTracking()
                .Where(item => item.CreatedAtUtc >= sinceUtc.UtcDateTime &&
                    (EF.Functions.Collate(item.Username, CaseInsensitiveCollation) == normalizedUsername ||
                     (item.Username == "" && EF.Functions.Collate(item.Identifier, CaseInsensitiveCollation) == normalizedUsername) ||
                     EF.Functions.Collate(item.Email, CaseInsensitiveCollation) == normalizedEmail))
                .OrderByDescending(item => item.CreatedAtUtc)
                .ToListAsync(cancellationToken);
            return entities.Select(ToModel).ToArray();
        }

        public async Task InvalidateOutstandingAsync(
            string username, string email, CancellationToken cancellationToken)
        {
            string normalizedUsername = username.Trim();
            string normalizedEmail = email.Trim();
            List<RegistrationChallengeEntity> outstanding = await db.RegistrationChallenges
                .Where(item => !item.IsUsed &&
                    (EF.Functions.Collate(item.Username, CaseInsensitiveCollation) == normalizedUsername ||
                     (item.Username == "" && EF.Functions.Collate(item.Identifier, CaseInsensitiveCollation) == normalizedUsername) ||
                     EF.Functions.Collate(item.Email, CaseInsensitiveCollation) == normalizedEmail))
                .ToListAsync(cancellationToken);

            foreach (RegistrationChallengeEntity entity in outstanding)
                entity.IsUsed = true;

            if (outstanding.Count > 0)
                await db.SaveChangesAsync(cancellationToken);
        }

        public async Task SaveAsync(
            RegistrationChallenge challenge, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(challenge);
            RegistrationChallengeEntity? entity = db.RegistrationChallenges.Local
                .FirstOrDefault(item => item.Id == challenge.Id);
            entity ??= await db.RegistrationChallenges.FindAsync(
                new object[] { challenge.Id }, cancellationToken);

            if (entity is null)
            {
                entity = new RegistrationChallengeEntity
                {
                    Id = challenge.Id,
                    Identifier = challenge.Username,
                    OtpHash = challenge.OtpHashBase64,
                    FullName = challenge.FullName,
                    Username = challenge.Username,
                    Email = challenge.Email,
                    OtpHashBase64 = challenge.OtpHashBase64
                };
                db.RegistrationChallenges.Add(entity);
            }

            entity.Identifier = challenge.Username;
            entity.OtpHash = challenge.OtpHashBase64;
            entity.FullName = challenge.FullName;
            entity.Username = challenge.Username;
            entity.Email = challenge.Email;
            entity.OtpHashBase64 = challenge.OtpHashBase64;
            entity.CreatedAtUtc = challenge.CreatedAtUtc.UtcDateTime;
            entity.ExpiresAtUtc = challenge.ExpiresAtUtc.UtcDateTime;
            entity.ResendAvailableAtUtc = challenge.ResendAvailableAtUtc.UtcDateTime;
            entity.FailedAttempts = challenge.FailedAttempts;
            entity.IsDelivered = challenge.IsDelivered;
            entity.IsUsed = challenge.IsUsed;
            entity.VerificationTokenHashBase64 = challenge.VerificationTokenHashBase64;
            await db.SaveChangesAsync(cancellationToken);
        }

        public async Task<bool> TryCreateClientAsync(
            RegisteredClientAccount account, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(account);
            await transaction.CreateSavepointAsync("RegistrationAccountInsert", cancellationToken);
            var entity = new Account
            {
                Id = account.Id,
                FullName = account.FullName,
                Username = account.Username,
                Email = account.Email,
                PasswordAlgorithm = account.PasswordHash.Algorithm,
                PasswordIterations = account.PasswordHash.Iterations,
                PasswordSaltBase64 = account.PasswordHash.SaltBase64,
                PasswordHashBase64 = account.PasswordHash.HashBase64,
                Role = account.Role.ToString(),
                Balance = account.Balance,
                IsActive = account.IsActive,
                EmailVerified = account.EmailVerified,
                CreatedAtUtc = account.CreatedAtUtc.UtcDateTime
            };

            db.Accounts.Add(entity);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.ReleaseSavepointAsync("RegistrationAccountInsert", cancellationToken);
                return true;
            }
            catch (DbUpdateException exception) when (IsUniqueViolation(exception))
            {
                await transaction.RollbackToSavepointAsync("RegistrationAccountInsert", cancellationToken);
                db.Entry(entity).State = EntityState.Detached;
                return false;
            }
        }

        private static bool IsUniqueViolation(DbUpdateException exception)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
            {
                if (current is SqlException sqlException &&
                    sqlException.Errors.Cast<SqlError>().Any(error => error.Number is 2601 or 2627))
                    return true;
            }
            return false;
        }

        private static RegistrationChallenge ToModel(RegistrationChallengeEntity entity) => new(
            entity.Id,
            entity.FullName,
            entity.Username,
            entity.Email,
            entity.OtpHashBase64,
            new DateTimeOffset(DateTime.SpecifyKind(entity.CreatedAtUtc, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(entity.ExpiresAtUtc, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(entity.ResendAvailableAtUtc, DateTimeKind.Utc)),
            entity.FailedAttempts,
            entity.IsDelivered,
            entity.IsUsed,
            entity.VerificationTokenHashBase64);
    }
}
