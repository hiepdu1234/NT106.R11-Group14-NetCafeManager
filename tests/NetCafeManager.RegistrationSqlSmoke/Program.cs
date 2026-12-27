using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Authentication.Registration;
using NetCafeManager.Shared.Security;

string? connectionString = Environment.GetEnvironmentVariable("NETCAFE_TEST_DB_CONNECTION");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("Set NETCAFE_TEST_DB_CONNECTION to a disposable SQL Server test database.");
    return 2;
}

var connectionBuilder = new SqlConnectionStringBuilder(connectionString);
if (!connectionBuilder.InitialCatalog.Contains("test", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("Safety check failed: database name must contain 'test'.");
    return 2;
}

var repository = new SqlServerRegistrationRepository(connectionString);
var options = new DbContextOptionsBuilder<NetCafeDbContext>().UseSqlServer(connectionString).Options;
var hasher = new Pbkdf2PasswordHasher(Pbkdf2PasswordHasher.MinimumAcceptedIterations);
string suffix = Guid.NewGuid().ToString("N")[..12];
string username = "regtest" + suffix;
string email = "regtest" + suffix + "@example.invalid";
PasswordHash passwordHash = hasher.HashPassword("SmokeTest-Password-123");

try
{
    // Two independent Server-like callers race for the same username/email.
    Task<bool>[] competing = Enumerable.Range(0, 2).Select(index =>
        repository.ExecuteAsync(async (tx, ct) =>
        {
            string candidateUsername = index == 0 ? username : username.ToUpperInvariant();
            string candidateEmail = index == 0 ? email : email.ToUpperInvariant();
            if (await tx.AccountExistsAsync(candidateUsername, candidateEmail, ct)) return false;
            await Task.Delay(100, ct);
            return await tx.TryCreateClientAsync(
                NewAccount(Guid.NewGuid(), candidateUsername, candidateEmail, passwordHash), ct);
        })).ToArray();

    bool[] results = await Task.WhenAll(competing);
    if (results.Count(result => result) != 1)
        throw new InvalidOperationException("Concurrent registration did not create exactly one account.");

    await using (var db = new NetCafeDbContext(options))
    {
        var account = await db.Accounts.SingleAsync(item =>
            EF.Functions.Collate(item.Username, "Latin1_General_100_CI_AS") == username);
        if (account.Role != "Client" || account.Balance != 0m || !account.IsActive || !account.EmailVerified)
            throw new InvalidOperationException("New Client account defaults are incorrect.");
    }

    // Used/locked challenges remain queryable so resend cannot erase cooldown or lockout evidence.
    Guid lockedChallengeId = Guid.NewGuid();
    string lockedUsername = username + "l";
    string lockedEmail = "l" + email;
    await repository.ExecuteAsync(async (tx, ct) =>
    {
        await tx.SaveAsync(new RegistrationChallenge(
            lockedChallengeId, "Registration SQL Smoke", lockedUsername, lockedEmail,
            "dGVzdA==", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5),
            DateTimeOffset.UtcNow.AddMinutes(2), FailedAttempts: 5, IsDelivered: true, IsUsed: true), ct);
        IReadOnlyList<RegistrationChallenge> recent = await tx.FindRecentAsync(
            lockedUsername.ToUpperInvariant(), lockedEmail.ToUpperInvariant(),
            DateTimeOffset.UtcNow.AddMinutes(-1), ct);
        if (recent.Count != 1 || !recent[0].IsUsed || recent[0].FailedAttempts != 5)
            throw new InvalidOperationException("Used/locked challenge was not retained for cooldown/lockout checks.");
        return true;
    });

    // Cancellation after a write must roll the whole transaction back.
    Guid cancelledChallengeId = Guid.NewGuid();
    using (var cancellation = new CancellationTokenSource())
    {
        try
        {
            await repository.ExecuteAsync(async (tx, ct) =>
            {
                await tx.SaveAsync(NewChallenge(cancelledChallengeId, username + "c", "c" + email), ct);
                cancellation.Cancel();
                ct.ThrowIfCancellationRequested();
                return true;
            }, cancellation.Token);
            throw new InvalidOperationException("Cancelled registration transaction unexpectedly committed.");
        }
        catch (OperationCanceledException) { }
    }
    await repository.ExecuteAsync(async (tx, ct) =>
    {
        if (await tx.FindAsync(cancelledChallengeId, ct) is not null)
            throw new InvalidOperationException("Cancelled transaction left a challenge row behind.");
        return true;
    });

    // A trigger forces the proof-consumption write to fail after account insertion.
    Guid challengeId = Guid.NewGuid();
    string rollbackUsername = username + "r";
    string rollbackEmail = "r" + email;
    await repository.ExecuteAsync(async (tx, ct) =>
    {
        await tx.SaveAsync(NewChallenge(challengeId, rollbackUsername, rollbackEmail), ct);
        return true;
    });

    await using (var connection = new SqlConnection(connectionString))
    {
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE OR ALTER TRIGGER dbo.TR_RegistrationSqlSmoke_RejectProofUse
            ON dbo.REGISTRATION_OTP
            AFTER UPDATE
            AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON d.Id = i.Id
                           WHERE i.IsUsed = 1 AND d.IsUsed = 0)
                    THROW 51999, 'Intentional registration smoke failure.', 1;
            END;
            """;
        await command.ExecuteNonQueryAsync();
    }

    bool rollbackObserved = false;
    try
    {
        await repository.ExecuteAsync(async (tx, ct) =>
        {
            if (await tx.AccountExistsAsync(rollbackUsername, rollbackEmail, ct))
                throw new InvalidOperationException("Rollback identity unexpectedly exists.");
            if (!await tx.TryCreateClientAsync(
                NewAccount(Guid.NewGuid(), rollbackUsername, rollbackEmail, passwordHash), ct))
                throw new InvalidOperationException("Could not create rollback probe account.");
            RegistrationChallenge challenge = (await tx.FindAsync(challengeId, ct))
                ?? throw new InvalidOperationException("Rollback challenge disappeared.");
            await tx.SaveAsync(challenge with { IsUsed = true }, ct);
            return true;
        });
    }
    catch (DbUpdateException)
    {
        rollbackObserved = true;
    }
    finally
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DROP TRIGGER IF EXISTS dbo.TR_RegistrationSqlSmoke_RejectProofUse;";
        await command.ExecuteNonQueryAsync();
    }

    if (!rollbackObserved)
        throw new InvalidOperationException("The proof-use trigger did not force the expected failure.");

    await repository.ExecuteAsync(async (tx, ct) =>
    {
        if (await tx.AccountExistsAsync(rollbackUsername, rollbackEmail, ct))
            throw new InvalidOperationException("Account insert was not rolled back after proof update failure.");
        return true;
    });

    Console.WriteLine("PASS: cross-call concurrency, case-insensitive uniqueness enforcement, account defaults, and atomic account/proof rollback.");
    return 0;
}
finally
{
    await using var connection = new SqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = """
        DELETE FROM dbo.REGISTRATION_OTP WHERE Username COLLATE Latin1_General_100_CI_AS IN (@rollbackUsername, @lockedUsername);
        DELETE FROM dbo.TAI_KHOAN WHERE TenDangNhap COLLATE Latin1_General_100_CI_AS IN (@username, @rollbackUsername);
        """;
    command.Parameters.AddWithValue("@username", username);
    command.Parameters.AddWithValue("@rollbackUsername", username + "r");
    command.Parameters.AddWithValue("@lockedUsername", username + "l");
    await command.ExecuteNonQueryAsync();
}

static RegisteredClientAccount NewAccount(Guid id, string username, string email, PasswordHash hash) =>
    new(id, "Registration SQL Smoke", username, email, hash, DateTimeOffset.UtcNow);

static RegistrationChallenge NewChallenge(Guid id, string username, string email) =>
    new(id, "Registration SQL Smoke", username, email, "dGVzdA==",
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5),
        DateTimeOffset.UtcNow.AddSeconds(30), IsDelivered: true);
