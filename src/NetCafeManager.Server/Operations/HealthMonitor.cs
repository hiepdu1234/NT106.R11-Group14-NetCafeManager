using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Networking;
using NetCafeManager.Shared.Operations;

namespace NetCafeManager.Server.Operations;

/// <summary>
/// Repeats the checks, remembers what changed and tells it: on the console, to the
/// administrator who asks for the report and, when configured, by mail.
/// </summary>
internal sealed class HealthMonitor(
    HealthChecks checks,
    DatabaseBackupJob backups,
    ServerMetrics metrics,
    MachineConnectionRegistry connections,
    AlertMailer? mailer = null,
    TimeProvider? timeProvider = null)
{
    internal static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(2);
    private const int AlertsKept = 100;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    // Guarded by _oneAtATime.
    private readonly Dictionary<string, string> _levels = new(StringComparer.Ordinal);
    private readonly List<HealthAlert> _alerts = [];
    private HealthReport? _report;
    // The first one after a full window; before that it would say little.
    private DateTimeOffset _nextActivity =
        (timeProvider ?? TimeProvider.System).GetUtcNow() + TimeSpan.FromMinutes(ServerMetrics.WindowMinutes);

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(CheckEvery, _clock);
        do
        {
            try
            {
                await RefreshAsync(cancellationToken);
                LogActivity();
                if (mailer is not null)
                {
                    await mailer.UpdateAsync(_report!, cancellationToken);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                ServerLog.Error("HEALTH_CHECK_FAILED", $"Khong kiem tra duoc suc khoe Server: {ex.GetType().Name}", ex);
            }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    // The requests that repeat all day are not logged one by one; this tells how they went.
    private void LogActivity()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        if (now < _nextActivity)
        {
            return;
        }

        // A little early, or a check that took longer this time would leave half a minute out.
        _nextActivity = now + TimeSpan.FromMinutes(ServerMetrics.WindowMinutes) - CheckEvery / 2;
        ServerActivity activity = _report!.Activity;
        ServerLog.ToFile(
            LogLevel.Info,
            "ACTIVITY",
            text: null,
            error: null,
            ("machines", activity.ConnectedMachines),
            ("connections", activity.Connections),
            ("minutes", activity.WindowMinutes),
            ("requests", activity.Requests),
            ("averageMs", activity.AverageMilliseconds),
            ("slowestMs", activity.SlowestMilliseconds),
            ("memoryMb", Environment.WorkingSet >> 20));
    }

    /// <summary>The report, at most a few seconds old.</summary>
    internal Task<HealthReport> GetAsync(CancellationToken cancellationToken) =>
        CheckAsync(FreshFor, cancellationToken);

    internal Task RefreshAsync(CancellationToken cancellationToken) =>
        CheckAsync(TimeSpan.Zero, cancellationToken);

    private async Task<HealthReport> CheckAsync(TimeSpan maximumAge, CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken);
        try
        {
            if (_report is null || _clock.GetUtcNow() - _report.CheckedAt >= maximumAge)
            {
                IReadOnlyList<HealthItem> items = await checks.RunAsync(cancellationToken);
                DateTimeOffset now = _clock.GetUtcNow();
                RememberChanges(items, now);
                _report = new HealthReport(
                    now,
                    HealthLevels.Worst(items.Select(item => item.Level)),
                    items,
                    [.. _alerts],
                    metrics.Snapshot(connections.ConnectedPrograms().Count),
                    backups.GetStatus());
            }

            // A backup starts and ends between two checks and must be seen at once.
            return _report with { Backup = backups.GetStatus() };
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    // An item that could not be checked keeps its level, so nothing is called repaired only
    // because SQL Server stopped answering.
    private void RememberChanges(IReadOnlyList<HealthItem> items, DateTimeOffset now)
    {
        foreach (HealthItem item in items)
        {
            string before = _levels.GetValueOrDefault(item.Key, HealthLevels.Good);
            _levels[item.Key] = item.Level;
            if (item.Level == before)
            {
                continue;
            }

            _alerts.Insert(0, new HealthAlert(now, item.Name, item.Level, item.Message));
            if (_alerts.Count > AlertsKept)
            {
                _alerts.RemoveAt(AlertsKept);
            }

            (string mark, LogLevel level) = item.Level switch
            {
                HealthLevels.Good => ("ĐÃ ỔN", LogLevel.Info),
                HealthLevels.Critical => ("NGHIÊM TRỌNG", LogLevel.Error),
                _ => ("CẢNH BÁO", LogLevel.Warning)
            };
            ServerLog.Write(
                level,
                "HEALTH_CHANGED",
                $"[{mark}] {item.Name}: {item.Message}",
                null,
                ("item", item.Key),
                ("health", item.Level));
        }
    }
}
