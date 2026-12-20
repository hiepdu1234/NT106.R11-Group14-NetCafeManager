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

// Two concurrent initializers must serialize and apply every migration only once.
DatabaseInitializationResult[] concurrent = await Task.WhenAll(
    initializer.InitializeAsync(options, CancellationToken.None),
    initializer.InitializeAsync(options, CancellationToken.None));
if (concurrent.Any(result => !result.IsSuccess) ||
    concurrent.Sum(result => result.AppliedMigrations.Count) != 8)
{
    Console.Error.WriteLine("Concurrent initialization failed or migration count was not exactly eight.");
    foreach (DatabaseInitializationResult result in concurrent)
        Console.Error.WriteLine($"{result.CurrentStep}: {result.ErrorCode} - {result.Message}");
    return 1;
}

await using (var connection = new SqlConnection(connectionString))
{
    await connection.OpenAsync();
    await AssertCountAsync(connection, "dbo.SCHEMA_MIGRATIONS", 7);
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

Console.WriteLine("PASS: first initialization, account creation timestamp, no demo rows, idempotent rerun, concurrent lock, checksum validation, and migration rollback.");
return 0;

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
