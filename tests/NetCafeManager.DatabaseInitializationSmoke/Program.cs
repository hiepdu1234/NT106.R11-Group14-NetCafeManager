using Microsoft.Data.SqlClient;
using NetCafeManager.Infrastructure.Database;

string? connectionString = Environment.GetEnvironmentVariable("NETCAFE_TEST_DB_CONNECTION");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("Set NETCAFE_TEST_DB_CONNECTION to a disposable SQL Server test database.");
    return 2;
}

var builder = new SqlConnectionStringBuilder(connectionString);
if (!builder.InitialCatalog.Contains("test", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("Safety check failed: test database name must contain 'test'.");
    return 2;
}

var initializer = new SqlServerDatabaseInitializer();
var options = new DatabaseSetupOptions(connectionString);
string migrations = Path.Combine(AppContext.BaseDirectory, "DatabaseMigrations");
int migrationCount = Directory.GetFiles(migrations, "*.sql").Length;

// Two concurrent initializers must serialize and apply every migration only once.
DatabaseInitializationResult[] concurrent = await Task.WhenAll(
    initializer.InitializeAsync(options, CancellationToken.None),
    initializer.InitializeAsync(options, CancellationToken.None));
if (concurrent.Any(result => !result.IsSuccess) ||
    concurrent.Sum(result => result.AppliedMigrations.Count) != migrationCount)
{
    Console.Error.WriteLine($"Concurrent initialization failed or migration count was not exactly {migrationCount}.");
    foreach (DatabaseInitializationResult result in concurrent)
        Console.Error.WriteLine($"{result.CurrentStep}: {result.ErrorCode} - {result.Message}");
    return 1;
}

await using (var connection = new SqlConnection(connectionString))
{
    await connection.OpenAsync();
    await AssertCountAsync(connection, "dbo.SCHEMA_MIGRATIONS", migrationCount);
    await AssertCountAsync(connection, "dbo.TAI_KHOAN", 0);
    await AssertCountAsync(connection, "dbo.MAY_TINH", 0);
    await AssertCountAsync(connection, "dbo.DICH_VU", 0);
    await AssertCountAsync(connection, "dbo.GOI_GIO", 0);
    await AssertColumnExistsAsync(connection, "dbo", "TAI_KHOAN", "CreatedAtUtc");
}

DatabaseInitializationResult second = await initializer.InitializeAsync(options, CancellationToken.None);
if (!second.IsSuccess || second.AppliedMigrations.Count != 0)
{
    Console.Error.WriteLine($"Second initialization failed or reran migrations: {second.Message}");
    return 1;
}

// Git may give the same files other line endings. That is not a changed migration.
foreach (string lineEnding in new[] { "\n", "\r\n" })
{
    string sameContent = Path.Combine(Path.GetTempPath(), "NetCafeManager-LineEnding-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(sameContent);
    try
    {
        foreach (string file in Directory.GetFiles(migrations, "*.sql"))
        {
            string sql = await File.ReadAllTextAsync(file);
            await File.WriteAllTextAsync(Path.Combine(sameContent, Path.GetFileName(file)),
                sql.Replace("\r\n", "\n").Replace("\n", lineEnding));
        }

        DatabaseInitializationResult again = await initializer.InitializeAsync(
            new DatabaseSetupOptions(connectionString, sameContent), CancellationToken.None);
        if (!again.IsSuccess || again.AppliedMigrations.Count != 0)
            throw new InvalidOperationException($"Other line endings were taken for changed migrations: {again.Message}");
    }
    finally
    {
        Directory.Delete(sameContent, recursive: true);
    }
}

// A previously applied migration whose file content changes must be rejected.
string checksumDirectory = Path.Combine(Path.GetTempPath(), "NetCafeManager-Checksum-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(checksumDirectory);
try
{
    await File.WriteAllTextAsync(
        Path.Combine(checksumDirectory, "001_initial_schema.sql"),
        "-- deliberately modified checksum\nSELECT 1;\n");

    DatabaseInitializationResult checksumResult = await initializer.InitializeAsync(
        new DatabaseSetupOptions(connectionString, checksumDirectory), CancellationToken.None);
    if (checksumResult.IsSuccess || checksumResult.ErrorCode != "MIGRATION_CHECKSUM_MISMATCH")
        throw new InvalidOperationException("Modified applied migration was not rejected by checksum validation.");
}
finally
{
    Directory.Delete(checksumDirectory, recursive: true);
}

// A deliberately failing migration must roll back its DDL and must not be recorded.
string failureDirectory = Path.Combine(Path.GetTempPath(), "NetCafeManager-MigrationFailure-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(failureDirectory);
try
{
    string failureMigration = Path.Combine(failureDirectory, "008_test_failure.sql");
    await File.WriteAllTextAsync(failureMigration, """
        SET XACT_ABORT ON;
        BEGIN TRY
            BEGIN TRANSACTION;
            CREATE TABLE dbo.__InitializerFailureProbe (Id INT NOT NULL);
            THROW 51099, 'Intentional migration failure for smoke test.', 1;
            COMMIT TRANSACTION;
        END TRY
        BEGIN CATCH
            IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
            THROW;
        END CATCH;
        """);

    DatabaseInitializationResult failed = await initializer.InitializeAsync(
        new DatabaseSetupOptions(connectionString, failureDirectory), CancellationToken.None);
    if (failed.IsSuccess || failed.CurrentStep != "ApplyMigration:008_test_failure.sql")
        throw new InvalidOperationException("The intentional migration failure was not reported correctly.");

    await using var connection = new SqlConnection(connectionString);
    await connection.OpenAsync();
    await AssertTableMissingAsync(connection, "dbo", "__InitializerFailureProbe");
    await AssertMigrationMissingAsync(connection, "008_test_failure.sql");
}
finally
{
    Directory.Delete(failureDirectory, recursive: true);
}

// Databases of the main branch and of the LAN package (another migration 007) keep their data.
foreach (bool lanPackage in new[] { false, true })
{
    var older = new SqlConnectionStringBuilder(connectionString) { Pooling = false };
    older.InitialCatalog += lanPackage ? "_FromLan" : "_FromMain";
    string published = Path.Combine(Path.GetTempPath(), "NetCafeManager-Published-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(published);
    try
    {
        foreach (string file in Directory.GetFiles(migrations, "*.sql")
            .Where(file => string.CompareOrdinal(Path.GetFileName(file), "008a") < 0))
            File.Copy(file, Path.Combine(published, Path.GetFileName(file)));
        const string replaced = "007_local_setup_registration_and_outbox.sql";
        if (lanPackage)
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", replaced), Path.Combine(published, replaced), overwrite: true);

        // The older server required the tables of that time only.
        DatabaseInitializationResult old = await initializer.InitializeAsync(
            new DatabaseSetupOptions(older.ConnectionString, published, RequiredTables: ["REGISTRATION_OTP"]),
            CancellationToken.None);
        if (!old.IsSuccess || old.AppliedMigrations.Count != 8)
            throw new InvalidOperationException($"The published migrations did not run: {old.Message}");

        const string lanRegistration = """
            INSERT dbo.REGISTRATION_OTP (Id, FullName, Username, Email, OtpHashBase64, ExpiresAtUtc, ResendAvailableAtUtc, CreatedAtUtc)
            VALUES (NEWID(), N'Cũ', N'cu', N'cu@example.invalid', 'x', SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME());
            """;
        await using var connection = new SqlConnection(older.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, "INSERT dbo.MAY_TINH (TenMay) VALUES (N'MAY-01');");
        await ExecuteAsync(connection, lanPackage ? lanRegistration : """
            INSERT dbo.REGISTRATION_OTP (Id, Identifier, Email, OtpHash, ExpiresAtUtc, ResendAvailableAtUtc, CreatedAtUtc)
            VALUES (NEWID(), N'cu', N'cu@example.invalid', 'x', SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME());
            """);

        DatabaseInitializationResult upgraded = await initializer.InitializeAsync(
            new DatabaseSetupOptions(older.ConnectionString), CancellationToken.None);
        if (!upgraded.IsSuccess || upgraded.AppliedMigrations.Count != migrationCount - 8)
            throw new InvalidOperationException($"{older.InitialCatalog} was not upgraded: {upgraded.Message}");

        await AssertCountAsync(connection,
            "dbo.REGISTRATION_OTP WHERE Identifier = N'cu' AND OtpHash = 'x'", 1);
        // After a rollback, server 1.x writes registrations without Identifier and OtpHash.
        if (lanPackage) await ExecuteAsync(connection, lanRegistration);
        await AssertCountAsync(connection, "dbo.REGISTRATION_OTP", lanPackage ? 2 : 1);
        await AssertCountAsync(connection, "dbo.MAY_TINH", 1);
        await AssertCountAsync(connection, "dbo.MACHINE_ENROLLMENT_TOKENS", 0);
        await AssertColumnExistsAsync(connection, "dbo", "MAY_TINH", "ProtectedKeyBase64");
        await AssertColumnExistsAsync(connection, "dbo", "MACHINE_ENROLLMENT_TOKENS", "DeviceType");
    }
    finally
    {
        Directory.Delete(published, recursive: true);
        await using var master = new SqlConnection(
            new SqlConnectionStringBuilder(older.ConnectionString) { InitialCatalog = "master" }.ConnectionString);
        await master.OpenAsync();
        string quoted = "[" + older.InitialCatalog.Replace("]", "]]") + "]";
        await ExecuteAsync(master, $"""
            IF DB_ID(N'{older.InitialCatalog.Replace("'", "''")}') IS NOT NULL
            BEGIN
                ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE {quoted};
            END;
            """);
    }
}

Console.WriteLine("PASS: first initialization, account creation timestamp, no demo rows, idempotent rerun, concurrent lock, line endings, checksum validation, migration rollback, and upgrade of databases of the main branch and of the LAN package.");
return 0;

static async Task ExecuteAsync(SqlConnection connection, string sql)
{
    await using var command = connection.CreateCommand();
    command.CommandText = sql;
    await command.ExecuteNonQueryAsync();
}

static async Task AssertCountAsync(SqlConnection connection, string table, int expected)
{
    await using var command = connection.CreateCommand();
    command.CommandText = $"SELECT COUNT_BIG(*) FROM {table};";
    long actual = Convert.ToInt64(await command.ExecuteScalarAsync());
    if (actual != expected)
        throw new InvalidOperationException($"Expected {expected} rows in {table}, found {actual}.");
}

static async Task AssertMigrationMissingAsync(SqlConnection connection, string migrationId)
{
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT_BIG(*) FROM dbo.SCHEMA_MIGRATIONS WHERE MigrationId = @Id;";
    command.Parameters.AddWithValue("@Id", migrationId);
    long count = Convert.ToInt64(await command.ExecuteScalarAsync());
    if (count != 0)
        throw new InvalidOperationException("Failed migration was incorrectly marked as applied.");
}

static async Task AssertTableMissingAsync(SqlConnection connection, string schema, string table)
{
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT CASE WHEN OBJECT_ID(QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table), N'U') IS NULL THEN 1 ELSE 0 END;";
    command.Parameters.AddWithValue("@Schema", schema);
    command.Parameters.AddWithValue("@Table", table);
    if (Convert.ToInt32(await command.ExecuteScalarAsync()) != 1)
        throw new InvalidOperationException("Failed migration DDL was not rolled back.");
}

static async Task AssertColumnExistsAsync(SqlConnection connection, string schema, string table, string column)
{
    await using var command = connection.CreateCommand();
    command.CommandText = @"
SELECT CASE WHEN EXISTS
(
    SELECT 1
    FROM sys.columns c
    INNER JOIN sys.tables t ON t.object_id = c.object_id
    INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
    WHERE s.name = @Schema AND t.name = @Table AND c.name = @Column
) THEN 1 ELSE 0 END;";
    command.Parameters.AddWithValue("@Schema", schema);
    command.Parameters.AddWithValue("@Table", table);
    command.Parameters.AddWithValue("@Column", column);
    if (Convert.ToInt32(await command.ExecuteScalarAsync()) != 1)
        throw new InvalidOperationException($"Missing column {schema}.{table}.{column}.");
}
