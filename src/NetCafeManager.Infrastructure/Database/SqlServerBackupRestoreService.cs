using Microsoft.Data.SqlClient;

namespace NetCafeManager.Infrastructure.Database;

public sealed record DatabaseBackupRestoreResult(
    bool IsSuccess,
    string Operation,
    string BackupFilePath,
    string DatabaseName,
    string Message);

/// <summary>
/// Performs verified full SQL Server backups (WITH CHECKSUM + RESTORE VERIFYONLY)
/// and controlled restores (supporting side-by-side restore via RESTORE FILELISTONLY
/// and automatic WITH MOVE relocation when restoring into a different database name).
/// </summary>
public sealed class SqlServerBackupRestoreService
{
    public async Task<DatabaseBackupRestoreResult> BackupAsync(
        string connectionString,
        string backupFilePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        string fullPath = ValidateBackupPath(backupFilePath);

        var targetBuilder = new SqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(targetBuilder.InitialCatalog))
        {
            throw new InvalidOperationException(
                "Connection string phải chỉ định tên Database cần sao lưu.");
        }

        string databaseName = targetBuilder.InitialCatalog;
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (UnauthorizedAccessException)
            {
                // The SQL Server service account may own the backup directory (e.g. MSSQL\Backup).
            }
        }

        var masterBuilder = new SqlConnectionStringBuilder(connectionString)
        {
            InitialCatalog = "master"
        };

        await using var connection = new SqlConnection(masterBuilder.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // COPY_ONLY leaves the backup chain of another tool alone and does not start one,
        // which in the full recovery model would let the log file grow without end.
        string quotedDb = QuoteIdentifier(databaseName);
        await using (var backupCmd = connection.CreateCommand())
        {
            backupCmd.CommandTimeout = 300;
            backupCmd.CommandText = $"""
                BACKUP DATABASE {quotedDb}
                TO DISK = @BackupPath
                WITH COPY_ONLY, FORMAT, INIT, CHECKSUM,
                     NAME = N'NetCafeManager Verified Full Backup';
                """;
            backupCmd.Parameters.AddWithValue("@BackupPath", fullPath);
            await backupCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await VerifyBackupSetAsync(connection, fullPath, cancellationToken);

        return new DatabaseBackupRestoreResult(
            true,
            "Backup",
            fullPath,
            databaseName,
            $"Đã sao lưu và xác minh checksum thành công database '{databaseName}' vào '{fullPath}'.");
    }

    public async Task<DatabaseBackupRestoreResult> RestoreAsync(
        string targetConnectionString,
        string backupFilePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetConnectionString);
        string fullPath = ValidateBackupPath(backupFilePath);

        var targetBuilder = new SqlConnectionStringBuilder(targetConnectionString);
        if (string.IsNullOrWhiteSpace(targetBuilder.InitialCatalog))
        {
            throw new InvalidOperationException(
                "Connection string phải chỉ định tên Database đích cần khôi phục.");
        }

        string databaseName = targetBuilder.InitialCatalog;
        var masterBuilder = new SqlConnectionStringBuilder(targetConnectionString)
        {
            InitialCatalog = "master"
        };

        await using var connection = new SqlConnection(masterBuilder.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        await VerifyBackupSetAsync(connection, fullPath, cancellationToken);

        bool exists;
        await using (var existsCmd = connection.CreateCommand())
        {
            existsCmd.CommandText = "SELECT CASE WHEN DB_ID(@DbName) IS NULL THEN 0 ELSE 1 END;";
            existsCmd.Parameters.AddWithValue("@DbName", databaseName);
            exists = Convert.ToInt32(await existsCmd.ExecuteScalarAsync(cancellationToken)) == 1;
        }

        List<(string LogicalName, string FileType, string OriginalPhysicalName)> backupFiles =
            await ReadBackupFileListAsync(connection, fullPath, cancellationToken);
        (string defaultDataDir, string defaultLogDir) =
            await ReadServerDefaultPathsAsync(connection, backupFiles, cancellationToken);

        string quotedDb = QuoteIdentifier(databaseName);
        try
        {
            if (exists)
            {
                await using var singleUserCmd = connection.CreateCommand();
                singleUserCmd.CommandTimeout = 120;
                singleUserCmd.CommandText = $"ALTER DATABASE {quotedDb} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;";
                await singleUserCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var restoreCmd = connection.CreateCommand())
            {
                restoreCmd.CommandTimeout = 300;
                restoreCmd.Parameters.AddWithValue("@BackupPath", fullPath);

                var moveClauses = new List<string>(backupFiles.Count);
                string safeDbFilePrefix = SanitizeFileSegment(databaseName);
                for (int i = 0; i < backupFiles.Count; i++)
                {
                    (string logicalName, string fileType, string originalPhysical) = backupFiles[i];
                    bool isLog = string.Equals(fileType, "L", StringComparison.OrdinalIgnoreCase);
                    string baseDir = isLog ? defaultLogDir : defaultDataDir;
                    string ext = Path.GetExtension(originalPhysical);
                    if (string.IsNullOrWhiteSpace(ext))
                    {
                        ext = isLog ? ".ldf" : ".mdf";
                    }

                    string targetPhysical = Path.Combine(baseDir, $"{safeDbFilePrefix}_{i}{ext}");
                    string logicalParam = $"@Logical{i}";
                    string physicalParam = $"@Physical{i}";
                    restoreCmd.Parameters.AddWithValue(logicalParam, logicalName);
                    restoreCmd.Parameters.AddWithValue(physicalParam, targetPhysical);
                    moveClauses.Add($"MOVE {logicalParam} TO {physicalParam}");
                }

                string moveSql = moveClauses.Count > 0
                    ? ", " + string.Join(", ", moveClauses)
                    : string.Empty;

                restoreCmd.CommandText = $"""
                    RESTORE DATABASE {quotedDb}
                    FROM DISK = @BackupPath
                    WITH REPLACE, CHECKSUM, RECOVERY{moveSql};
                    """;
                await restoreCmd.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        finally
        {
            try
            {
                await using var multiUserCmd = connection.CreateCommand();
                multiUserCmd.CommandText = $"IF DB_ID(@DbName) IS NOT NULL ALTER DATABASE {quotedDb} SET MULTI_USER;";
                multiUserCmd.Parameters.AddWithValue("@DbName", databaseName);
                await multiUserCmd.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch
            {
                // Best-effort restore of MULTI_USER state on failure.
            }
        }

        return new DatabaseBackupRestoreResult(
            true,
            "Restore",
            fullPath,
            databaseName,
            $"Đã khôi phục thành công database '{databaseName}' từ '{fullPath}'.");
    }

    /// <summary>
    /// Restores the backup into a temporary database next to the real one, checks it and drops
    /// it. Throws when the backup cannot be used. The real database is not touched.
    /// </summary>
    public async Task TestRestoreAsync(
        string connectionString,
        string backupFilePath,
        CancellationToken cancellationToken = default)
    {
        var temporary = new SqlConnectionStringBuilder(connectionString) { Pooling = false };
        if (string.IsNullOrWhiteSpace(temporary.InitialCatalog))
        {
            throw new InvalidOperationException("Connection string phải chỉ định tên Database.");
        }

        temporary.InitialCatalog += TestDatabaseSuffix;
        // One left behind by a server that was switched off half way cannot be restored over.
        await DropAsync(temporary);
        try
        {
            await RestoreAsync(temporary.ConnectionString, backupFilePath, cancellationToken);
            await using var connection = new SqlConnection(temporary.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            // Not DBCC CHECKDB: its allocation part asks for 22 MB of query memory at once. When
            // Windows is short of memory it waits for that, seen up to 14 seconds, and every
            // query of the real database queues behind it. One table at a time asks for 1 MB.
            // Nobody else uses this copy, so it can be locked instead of checked in a snapshot.
            // Without the extended checks, a table with an index on a computed column, such as
            // TAI_KHOAN, gets none of its indexes compared with its rows.
            command.CommandText = """
                DECLARE @check nvarchar(max) = N'';
                SELECT @check += N'DBCC CHECKTABLE(N''' +
                    REPLACE(QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name), N'''', N'''''') +
                    N''') WITH NO_INFOMSGS, TABLOCK, EXTENDED_LOGICAL_CHECKS; '
                FROM sys.tables;
                EXEC (@check);
                DBCC CHECKCATALOG WITH NO_INFOMSGS;
                SELECT COUNT(*) FROM dbo.SCHEMA_MIGRATIONS;
                """;
            if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 0)
            {
                throw new InvalidOperationException("Bản sao không có lịch sử nâng cấp CSDL.");
            }
        }
        finally
        {
            await DropAsync(temporary);
        }
    }

    /// <summary>Only ever added to the name of a database that is dropped again.</summary>
    public const string TestDatabaseSuffix = "_KiemTraBanSao";

    private static async Task DropAsync(SqlConnectionStringBuilder database)
    {
        string quoted = QuoteIdentifier(database.InitialCatalog);
        var master = new SqlConnectionStringBuilder(database.ConnectionString) { InitialCatalog = "master" };
        try
        {
            await using var connection = new SqlConnection(master.ConnectionString);
            await connection.OpenAsync(CancellationToken.None);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 120;
            command.CommandText = $"""
                IF DB_ID(@Name) IS NOT NULL
                BEGIN
                    IF DATABASEPROPERTYEX(@Name, 'Status') = 'ONLINE'
                        ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE {quoted};
                END;
                """;
            command.Parameters.AddWithValue("@Name", database.InitialCatalog);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (SqlException)
        {
            // The next test replaces it. The result of this test must not be lost.
        }
    }

    public static async Task<string> ResolveServerDefaultBackupDirectoryAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        var masterBuilder = new SqlConnectionStringBuilder(connectionString)
        {
            InitialCatalog = "master"
        };
        await using var connection = new SqlConnection(masterBuilder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT CONVERT(NVARCHAR(4000), SERVERPROPERTY('InstanceDefaultBackupPath'));";
        string? path = Convert.ToString(await cmd.ExecuteScalarAsync(cancellationToken));
        return string.IsNullOrWhiteSpace(path) ? Path.GetTempPath() : path.Trim();
    }

    private static async Task<List<(string LogicalName, string FileType, string OriginalPhysicalName)>> ReadBackupFileListAsync(
        SqlConnection masterConnection,
        string fullPath,
        CancellationToken cancellationToken)
    {
        var list = new List<(string, string, string)>();
        await using var cmd = masterConnection.CreateCommand();
        cmd.CommandTimeout = 120;
        cmd.CommandText = "RESTORE FILELISTONLY FROM DISK = @BackupPath;";
        cmd.Parameters.AddWithValue("@BackupPath", fullPath);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string logical = Convert.ToString(reader["LogicalName"]) ?? string.Empty;
            string type = Convert.ToString(reader["Type"]) ?? "D";
            string physical = Convert.ToString(reader["PhysicalName"]) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(logical))
            {
                list.Add((logical, type, physical));
            }
        }

        return list;
    }

    private static async Task<(string DataDir, string LogDir)> ReadServerDefaultPathsAsync(
        SqlConnection masterConnection,
        List<(string LogicalName, string FileType, string OriginalPhysicalName)> backupFiles,
        CancellationToken cancellationToken)
    {
        await using var cmd = masterConnection.CreateCommand();
        cmd.CommandText = """
            SELECT
                CONVERT(NVARCHAR(4000), SERVERPROPERTY('InstanceDefaultDataPath')) AS DataPath,
                CONVERT(NVARCHAR(4000), SERVERPROPERTY('InstanceDefaultLogPath')) AS LogPath;
            """;
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
        string? dataPath = null;
        string? logPath = null;
        if (await reader.ReadAsync(cancellationToken))
        {
            dataPath = Convert.ToString(reader["DataPath"])?.Trim();
            logPath = Convert.ToString(reader["LogPath"])?.Trim();
        }

        string fallbackDir = backupFiles
            .Select(f => Path.GetDirectoryName(f.OriginalPhysicalName))
            .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))
            ?? Path.GetTempPath();

        return (
            string.IsNullOrWhiteSpace(dataPath) ? fallbackDir : dataPath,
            string.IsNullOrWhiteSpace(logPath) ? fallbackDir : logPath);
    }

    private static async Task VerifyBackupSetAsync(
        SqlConnection masterConnection,
        string fullPath,
        CancellationToken cancellationToken)
    {
        await using var verifyCmd = masterConnection.CreateCommand();
        verifyCmd.CommandTimeout = 180;
        verifyCmd.CommandText = "RESTORE VERIFYONLY FROM DISK = @BackupPath WITH CHECKSUM;";
        verifyCmd.Parameters.AddWithValue("@BackupPath", fullPath);
        await verifyCmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string ValidateBackupPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new ArgumentException("Đường dẫn tệp sao lưu (.bak) không được để trống.", nameof(rawPath));
        }

        string fullPath = Path.GetFullPath(rawPath.Trim());
        if (!string.Equals(Path.GetExtension(fullPath), ".bak", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Tệp sao lưu phải có phần mở rộng .bak.", nameof(rawPath));
        }

        return fullPath;
    }

    private static string SanitizeFileSegment(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }

    private static string QuoteIdentifier(string identifier) =>
        "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";
}
