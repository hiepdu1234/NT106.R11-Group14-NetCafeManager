using System.Data;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace NetCafeManager.Infrastructure.Database;

/// <summary>
/// Creates the configured database and applies ordered SQL migration files.
/// Existing application databases without migration history are deliberately
/// not modified: their migration baseline must be verified first.
/// </summary>
public sealed class SqlServerDatabaseInitializer : IDatabaseInitializer
{
    private const string LockResource = "NetCafeManager.Database.Migrations";
    private static readonly Regex GoSeparator = new(
        @"^\s*GO\s*(?:--.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>
    /// Checksums of earlier published contents of a migration, with LF and with CRLF. What they
    /// lack is added by a later migration, so a database that has them can be upgraded.
    /// </summary>
    private static readonly Dictionary<string, string[]> ReplacedContents = new(StringComparer.OrdinalIgnoreCase)
    {
        // The shape on the main branch on 2026-12-24, completed by migration 008a.
        ["007_local_setup_registration_and_outbox.sql"] =
        [
            "3FAF4EA9154D604BD8EB858F0210DF000CB5832ED62E79A11DE094233E000032",
            "478F2D0D0A1F7339A43E64C9B1AA1BCA8C043276CDE22B9AEEB323F43E2D58BD"
        ]
    };

    public async Task<DatabaseInitializationResult> InitializeAsync(
        DatabaseSetupOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ConnectionString);

        var applied = new List<string>();
        string step = "ValidateOptions";
        try
        {
            var targetBuilder = new SqlConnectionStringBuilder(options.ConnectionString);
            if (string.IsNullOrWhiteSpace(targetBuilder.InitialCatalog))
            {
                return Failure(step, "DATABASE_NAME_REQUIRED",
                    "Connection string phải chỉ định Database hoặc Initial Catalog.", applied);
            }

            string databaseName = targetBuilder.InitialCatalog;
            bool historyExistedBeforeInitialization;
            bool applicationSchemaExistedBeforeInitialization;

            step = "ConnectToSqlServer";
            var masterBuilder = new SqlConnectionStringBuilder(options.ConnectionString)
            {
                InitialCatalog = "master"
            };
            await using (var master = new SqlConnection(masterBuilder.ConnectionString))
            {
                await master.OpenAsync(cancellationToken);
                string createLockResource = $"NetCafeManager.Database.Create:{databaseName.ToUpperInvariant()}";
                await AcquireApplicationLockAsync(master, createLockResource, cancellationToken);
                try
                {
                    step = "CheckDatabase";
                    bool databaseExists = await DatabaseExistsAsync(master, databaseName, cancellationToken);
                    if (!databaseExists)
                    {
                        step = "CreateDatabase";
                        await using var create = master.CreateCommand();
                        create.CommandTimeout = 120;
                        create.CommandText = $"CREATE DATABASE {QuoteIdentifier(databaseName)};";
                        try
                        {
                            await create.ExecuteNonQueryAsync(cancellationToken);
                        }
                        catch (SqlException exception)
                        {
                            bool wasCreatedByAnotherProcess = exception.Number == 1801 &&
                                await DatabaseExistsAsync(master, databaseName, cancellationToken);
                            if (!wasCreatedByAnotherProcess) throw;
                        }
                    }
                }
                finally
                {
                    await ReleaseApplicationLockAsync(master, createLockResource);
                }
            }

            await using var connection = new SqlConnection(targetBuilder.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            step = "AcquireMigrationLock";
            await AcquireApplicationLockAsync(connection, LockResource, cancellationToken);
            try
            {
                step = "InspectExistingSchema";
                historyExistedBeforeInitialization = await TableExistsAsync(
                    connection, "dbo", "SCHEMA_MIGRATIONS", cancellationToken);
                applicationSchemaExistedBeforeInitialization = await HasAnyApplicationTableAsync(
                    connection, cancellationToken);

                step = "CreateMigrationHistory";
                await EnsureHistoryTableAsync(connection, cancellationToken);

                bool hasHistoryRows = await HasMigrationHistoryRowsAsync(connection, cancellationToken);
                if (applicationSchemaExistedBeforeInitialization &&
                    (!historyExistedBeforeInitialization || !hasHistoryRows))
                {
                    return Failure("InspectExistingSchema", "MIGRATION_HISTORY_MISSING",
                        "Database đã có bảng nghiệp vụ nhưng chưa có lịch sử migration đáng tin cậy. " +
                        "Initializer không tự chạy lại migration cũ. Cần đối chiếu schema thực tế " +
                        "và thiết lập baseline migration trước khi tiếp tục.", applied);
                }

                step = "LoadMigrationFiles";
                string migrationsDirectory = ResolveMigrationsDirectory(options.MigrationsDirectory);
                if (!Directory.Exists(migrationsDirectory))
                {
                    return Failure(step, "MIGRATIONS_DIRECTORY_NOT_FOUND",
                        $"Không tìm thấy thư mục migration: {migrationsDirectory}", applied);
                }

                string[] files = Directory.GetFiles(migrationsDirectory, "*.sql")
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (files.Length == 0)
                {
                    return Failure(step, "NO_MIGRATIONS_FOUND",
                        "Không tìm thấy file SQL migration nào.", applied);
                }

                foreach (string file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string migrationName = Path.GetFileName(file);
                    string sql = await File.ReadAllTextAsync(file, Encoding.UTF8, cancellationToken);
                    string checksum = ChecksumOf(WithLineFeeds(sql));

                    step = $"CheckMigration:{migrationName}";
                    string? existingChecksum = await GetAppliedChecksumAsync(
                        connection, migrationName, cancellationToken);
                    if (existingChecksum is not null)
                    {
                        if (!IsKnownContent(migrationName, sql, existingChecksum))
                        {
                            return Failure(step, "MIGRATION_CHECKSUM_MISMATCH",
                                $"Migration {migrationName} đã được áp dụng nhưng nội dung file đã thay đổi. " +
                                "Không tự chạy lại migration này.", applied);
                        }

                        continue;
                    }

                    step = $"ApplyMigration:{migrationName}";
                    await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
                        IsolationLevel.ReadCommitted, cancellationToken);
                    try
                    {
                        foreach (string batch in SplitBatches(sql))
                        {
                            if (string.IsNullOrWhiteSpace(batch)) continue;
                            await using var command = connection.CreateCommand();
                            command.Transaction = transaction;
                            command.CommandTimeout = 180;
                            command.CommandText = batch;
                            await command.ExecuteNonQueryAsync(cancellationToken);
                        }

                        await using (var historyInsert = connection.CreateCommand())
                        {
                            historyInsert.Transaction = transaction;
                            historyInsert.CommandText = @"
INSERT INTO dbo.SCHEMA_MIGRATIONS
    (MigrationId, Name, AppliedAtUtc, Checksum, ApplicationVersion)
VALUES
    (@MigrationId, @Name, SYSUTCDATETIME(), @Checksum, @ApplicationVersion);";
                            historyInsert.Parameters.AddWithValue("@MigrationId", migrationName);
                            historyInsert.Parameters.AddWithValue("@Name", migrationName);
                            historyInsert.Parameters.AddWithValue("@Checksum", checksum);
                            historyInsert.Parameters.AddWithValue("@ApplicationVersion",
                                (object?)options.ApplicationVersion ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown");
                            await historyInsert.ExecuteNonQueryAsync(cancellationToken);
                        }

                        await transaction.CommitAsync(cancellationToken);
                        applied.Add(migrationName);
                    }
                    catch
                    {
                        try { await transaction.RollbackAsync(CancellationToken.None); }
                        catch { /* The migration may already have rolled back its outer transaction. */ }
                        throw;
                    }
                }

                step = "ValidateRequiredTables";
                string[] requiredTables = (options.RequiredTables ?? DefaultRequiredTables)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (string table in requiredTables)
                {
                    if (!await TableExistsAsync(connection, "dbo", table, cancellationToken))
                    {
                        return Failure(step, "REQUIRED_TABLE_MISSING",
                            $"Thiếu bảng bắt buộc dbo.{table} sau khi chạy migration.", applied);
                    }
                }

                return new DatabaseInitializationResult(
                    true, "Completed", applied, null,
                    applied.Count == 0
                        ? "Database đã được khởi tạo; không có migration mới cần chạy."
                        : $"Khởi tạo database thành công. Đã áp dụng {applied.Count} migration.");
            }
            finally
            {
                await ReleaseApplicationLockAsync(connection, LockResource);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure(step, "INITIALIZATION_CANCELLED",
                "Quá trình khởi tạo database đã bị hủy.", applied);
        }
        catch (Exception exception)
        {
            return Failure(step, "DATABASE_INITIALIZATION_FAILED", exception.Message, applied);
        }
    }

    private static readonly string[] DefaultRequiredTables =
    [
        "SCHEMA_MIGRATIONS", "TAI_KHOAN", "MAY_TINH", "GOI_GIO", "DICH_VU",
        "PHIEN_SU_DUNG", "CHI_TIET_DICH_VU", "HOA_DON", "GIAO_DICH_NAP",
        "PASSWORD_RESET_OTP", "LENH_DIEU_KHIEN", "CHINH_SACH_CHAN",
        "VI_PHAM_CHINH_SACH", "GIAO_DICH_HOAN_TIEN", "NHAT_KY_QUAN_TRI",
        "LICH_SU_TRANG_THAI_MAY", "SYSTEM_SETTINGS", "REGISTRATION_OTP",
        "MACHINE_ENROLLMENT_TOKENS", "SYNC_OUTBOX"
    ];

    private static DatabaseInitializationResult Failure(
        string step, string code, string message, IReadOnlyList<string> applied) =>
        new(false, step, applied.ToArray(), code, message);

    private static async Task<bool> DatabaseExistsAsync(
        SqlConnection connection, string databaseName, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CASE WHEN DB_ID(@DatabaseName) IS NULL THEN 0 ELSE 1 END;";
        command.Parameters.AddWithValue("@DatabaseName", databaseName);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task<bool> TableExistsAsync(
        SqlConnection connection, string schema, string table, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = @"SELECT CASE WHEN OBJECT_ID(QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table), N'U') IS NULL THEN 0 ELSE 1 END;";
        command.Parameters.AddWithValue("@Schema", schema);
        command.Parameters.AddWithValue("@Table", table);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task<bool> HasAnyApplicationTableAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        string[] applicationTables =
        [
            "TAI_KHOAN", "MAY_TINH", "GOI_GIO", "DICH_VU", "PHIEN_SU_DUNG",
            "CHI_TIET_DICH_VU", "HOA_DON", "GIAO_DICH_NAP", "PASSWORD_RESET_OTP",
            "LENH_DIEU_KHIEN", "CHINH_SACH_CHAN", "VI_PHAM_CHINH_SACH",
            "GIAO_DICH_HOAN_TIEN", "NHAT_KY_QUAN_TRI", "LICH_SU_TRANG_THAI_MAY"
        ];

        foreach (string table in applicationTables)
        {
            if (await TableExistsAsync(connection, "dbo", table, cancellationToken))
                return true;
        }
        return false;
    }

    private static async Task EnsureHistoryTableAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = @"
IF OBJECT_ID(N'dbo.SCHEMA_MIGRATIONS', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SCHEMA_MIGRATIONS
    (
        MigrationId NVARCHAR(200) NOT NULL CONSTRAINT PK_SCHEMA_MIGRATIONS PRIMARY KEY,
        Name NVARCHAR(260) NOT NULL,
        AppliedAtUtc DATETIME2(7) NOT NULL,
        Checksum CHAR(64) NOT NULL,
        ApplicationVersion NVARCHAR(50) NOT NULL
    );
END;";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> HasMigrationHistoryRowsAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.SCHEMA_MIGRATIONS) THEN 1 ELSE 0 END;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task<string?> GetAppliedChecksumAsync(
        SqlConnection connection, string migrationId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Checksum FROM dbo.SCHEMA_MIGRATIONS WHERE MigrationId = @Id;";
        command.Parameters.AddWithValue("@Id", migrationId);
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToString(value);
    }

    private static async Task AcquireApplicationLockAsync(
        SqlConnection connection, string resource, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = @"
DECLARE @Result INT;
EXEC @Result = sys.sp_getapplock
    @Resource = @Resource,
    @LockMode = 'Exclusive',
    @LockOwner = 'Session',
    @LockTimeout = 60000;
IF @Result < 0 THROW 51000, 'Cannot acquire database initialization lock.', 1;";
        command.Parameters.AddWithValue("@Resource", resource);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ReleaseApplicationLockAsync(SqlConnection connection, string resource)
    {
        if (connection.State != ConnectionState.Open) return;
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "EXEC sys.sp_releaseapplock @Resource = @Resource, @LockOwner = 'Session';";
            command.Parameters.AddWithValue("@Resource", resource);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch { /* Closing the SQL connection also releases a session-owned lock. */ }
    }

    /// <summary>
    /// Git changes the line endings of a file from one computer to the next. That is not a
    /// change of the migration, and databases of earlier versions recorded either kind.
    /// </summary>
    private static bool IsKnownContent(string migrationName, string sql, string existingChecksum)
    {
        string withLineFeeds = WithLineFeeds(sql);
        string[] known =
        [
            ChecksumOf(withLineFeeds),
            ChecksumOf(withLineFeeds.Replace("\n", "\r\n", StringComparison.Ordinal)),
            ChecksumOf(sql),
            .. ReplacedContents.GetValueOrDefault(migrationName, [])
        ];
        return known.Contains(existingChecksum, StringComparer.OrdinalIgnoreCase);
    }

    private static string WithLineFeeds(string sql) => sql.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string ChecksumOf(string sql) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));

    private static IEnumerable<string> SplitBatches(string sql)
    {
        int start = 0;
        foreach (Match match in GoSeparator.Matches(sql))
        {
            yield return sql[start..match.Index];
            start = match.Index + match.Length;
        }
        yield return sql[start..];
    }

    private static string ResolveMigrationsDirectory(string? configuredDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredDirectory)) return Path.GetFullPath(configuredDirectory);
        string outputDirectory = Path.Combine(AppContext.BaseDirectory, "DatabaseMigrations");
        if (Directory.Exists(outputDirectory)) return outputDirectory;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "database", "migrations"));
    }

    private static string QuoteIdentifier(string identifier) => "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";
}
