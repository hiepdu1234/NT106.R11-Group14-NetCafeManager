using System.Diagnostics;
using Microsoft.Data.SqlClient;
using NetCafeManager.Infrastructure.Database;
using NetCafeManager.Server.Logging;
using NetCafeManager.Shared.Operations;

namespace NetCafeManager.Server.Operations;

/// <summary>
/// Makes a backup when the newest one is older than the interval, so a server that is off at
/// night makes up for it when it is started. Every backup is restored into a temporary
/// database before it counts.
/// </summary>
internal sealed class DatabaseBackupJob
{
    private static readonly TimeSpan FirstCheckAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);
    private static readonly TimeSpan BetweenRequests = TimeSpan.FromMinutes(1);
    private const int FilesShown = 100;

    private readonly string _connectionString;
    private readonly BackupOptions _options;
    private readonly TimeProvider _clock;
    private readonly BackupStore? _store;
    private readonly SqlServerBackupRestoreService _backups = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _sync = new();
    private BackupAttempt? _lastAttempt;
    private bool _requested;
    private bool _running;

    internal DatabaseBackupJob(string connectionString, BackupOptions options, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(options);
        _connectionString = connectionString;
        _options = options;
        _clock = clock ?? TimeProvider.System;
        if (options.Directory is not null)
        {
            _store = new BackupStore(
                options.Directory,
                new SqlConnectionStringBuilder(connectionString).InitialCatalog);
        }
    }

    internal string? Directory => _options.Directory;

    /// <summary>Runs after every attempt, for example to look at the state again.</summary>
    internal Func<CancellationToken, Task>? Finished { get; set; }

    internal BackupStatus GetStatus()
    {
        IReadOnlyList<BackupFile> files = _store?.List() ?? [];
        lock (_sync)
        {
            return new BackupStatus(
                _store is not null,
                _options.Directory,
                (int)_options.Interval.TotalHours,
                (int)_options.Keep.TotalDays,
                _running || _requested,
                NextAt(files),
                _lastAttempt,
                [.. files.Take(FilesShown)]);
        }
    }

    /// <summary>Asks for a backup now. Returns null when it will start, else why it will not.</summary>
    internal string? RequestNow()
    {
        if (_store is null)
        {
            return "Chưa đặt thư mục sao lưu trên máy chủ (NETCAFE_BACKUP_DIRECTORY).";
        }

        lock (_sync)
        {
            if (_running || _requested)
            {
                return "Đang có một lần sao lưu chạy.";
            }

            if (_lastAttempt is { Succeeded: true } last &&
                _clock.GetUtcNow() - last.FinishedAt < BetweenRequests)
            {
                return "Vừa sao lưu xong chưa đầy một phút.";
            }

            _requested = true;
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }

        return null;
    }

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        if (_store is null)
        {
            return;
        }

        TimeSpan wait = FirstCheckAfter;
        while (true)
        {
            await _wake.WaitAsync(wait, cancellationToken);
            wait = CheckEvery;
            try
            {
                await RunDueAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                // SQL Server reports a cancelled statement as an error of its own.
                cancellationToken.ThrowIfCancellationRequested();
                ServerLog.Error("BACKUP_FAILED", $"Loi sao luu tu dong: {ex.GetType().Name}", ex);
            }
        }
    }

    /// <summary>Returns false when it was not time for a backup.</summary>
    internal async Task<bool> RunDueAsync(CancellationToken cancellationToken)
    {
        if (_store is null)
        {
            return false;
        }

        DateTimeOffset? next = GetStatus().NextAt;
        lock (_sync)
        {
            if (_running || (!_requested && next > _clock.GetUtcNow()))
            {
                return false;
            }

            _running = true;
            _requested = false;
        }

        BackupAttempt? attempt = null;
        var elapsed = Stopwatch.StartNew();
        try
        {
            attempt = await BackUpAsync(_store, cancellationToken);
            ServerLog.Write(
                attempt.Succeeded ? LogLevel.Info : LogLevel.Error,
                attempt.Succeeded ? "BACKUP_DONE" : "BACKUP_FAILED",
                $"Sao lưu tự động: {attempt.Message}",
                null,
                ("restoreTested", attempt.RestoreTested),
                ("elapsedMs", elapsed.ElapsedMilliseconds));
        }
        finally
        {
            lock (_sync)
            {
                _running = false;
                _lastAttempt = attempt ?? _lastAttempt;
            }
        }

        if (Finished is not null)
        {
            await Finished(cancellationToken);
        }

        return true;
    }

    private DateTimeOffset? NextAt(IReadOnlyList<BackupFile> files)
    {
        if (_store is null)
        {
            return null;
        }

        // A file from the future, after the clock was set back, must not stop the backups.
        DateTimeOffset now = _clock.GetUtcNow();
        BackupFile? newest = files.FirstOrDefault(file => file.CreatedAt <= now);
        DateTimeOffset due = newest is null ? now : newest.CreatedAt + _options.Interval;
        if (_lastAttempt is { Succeeded: false } failed && failed.FinishedAt + RetryAfterFailure > due)
        {
            due = failed.FinishedAt + RetryAfterFailure;
        }

        return due;
    }

    private async Task<BackupAttempt> BackUpAsync(BackupStore store, CancellationToken cancellationToken)
    {
        try
        {
            await _backups.BackupAsync(_connectionString, store.UnfinishedPath, cancellationToken);
        }
        catch (Exception ex) when (IsReportable(ex, cancellationToken))
        {
            return Failed("Không sao lưu được: " + Explain(ex));
        }

        if (!File.Exists(store.UnfinishedPath))
        {
            return Failed("Không thấy tệp SQL Server vừa ghi. Sao lưu tự động cần SQL Server chạy cùng máy với Server.");
        }

        string? notTested = null;
        try
        {
            await _backups.TestRestoreAsync(_connectionString, store.UnfinishedPath, cancellationToken);
        }
        catch (SqlException ex) when (IsPermission(ex))
        {
            // The checksums were right, so the file is still worth keeping.
            notTested = "chưa phục hồi thử được vì tài khoản SQL không có quyền tạo CSDL";
        }
        catch (Exception ex) when (IsReportable(ex, cancellationToken))
        {
            return Failed("Bản sao không phục hồi thử được: " + Explain(ex));
        }

        try
        {
            BackupFile file = store.Accept(_clock.GetUtcNow());
            int deleted = store.DeleteOlderThan(_clock.GetUtcNow() - _options.Keep);
            return new BackupAttempt(
                _clock.GetUtcNow(),
                Succeeded: true,
                RestoreTested: notTested is null,
                $"Đã tạo {file.Name}, {notTested ?? "đã phục hồi thử"}" +
                (deleted > 0 ? $", xóa {deleted} bản quá hạn." : "."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failed("Không lưu được bản sao: " + Explain(ex));
        }
    }

    private BackupAttempt Failed(string message) =>
        new(_clock.GetUtcNow(), Succeeded: false, RestoreTested: false, message);

    private static bool IsReportable(Exception error, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        error is SqlException or InvalidOperationException or IOException or UnauthorizedAccessException;

    private static bool IsPermission(SqlException error) =>
        error.Number is 262 or 916 or 3110 or 15247;

    private static string Explain(Exception error) => error switch
    {
        SqlException { Number: 3201 } => "SQL Server không ghi được vào thư mục sao lưu (SQL 3201).",
        SqlException { Number: 112 or 1105 or 3202 or 3257 } sql => $"ổ đĩa đầy hoặc lỗi ghi (SQL {sql.Number}).",
        SqlException sql when IsPermission(sql) => $"tài khoản SQL không có quyền sao lưu (SQL {sql.Number}).",
        SqlException sql => $"SQL Server báo lỗi {sql.Number}.",
        UnauthorizedAccessException => "Server không có quyền ghi vào thư mục sao lưu.",
        IOException => "lỗi đọc ghi tệp.",
        _ => error.Message
    };
}
