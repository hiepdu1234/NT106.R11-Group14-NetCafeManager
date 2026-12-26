using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Logging;
using NetCafeManager.Shared.Administration;

namespace NetCafeManager.Server.Sync;

/// <summary>
/// Background Outbox worker that synchronizes workstation snapshots to Supabase
/// with version monotonicity, idempotency, exponential retry backoff, and full
/// isolation so cloud/Internet outages never block LAN operations.
/// </summary>
public sealed class SupabaseOutboxSyncWorker
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly DbContextOptions<NetCafeDbContext> _dbOptions;
    private readonly ISupabaseMachineSyncClient? _client;
    private readonly SupabaseSyncOptions? _syncOptions;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _nextRetryAt = new();

    private int _isOnline;
    private long _lastSyncedTicks;
    private string _lastStatusMessage;

    public SupabaseOutboxSyncWorker(
        string connectionString,
        ISupabaseMachineSyncClient? client = null,
        SupabaseSyncOptions? syncOptions = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _dbOptions = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _client = client;
        _syncOptions = syncOptions;
        _clock = timeProvider ?? TimeProvider.System;
        _lastStatusMessage = client is null
            ? "Chưa cấu hình Supabase (chỉ vận hành LAN)."
            : "Đã bật đồng bộ Supabase; đang chờ chu kỳ đồng bộ.";
    }

    public bool IsConfigured => _client is not null;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (_client is null)
        {
            return;
        }

        TimeSpan interval = _syncOptions?.PollInterval ?? TimeSpan.FromSeconds(5);
        bool failing = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingBatchAsync(cancellationToken);
                failing = false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _isOnline, 0);
                _lastStatusMessage = $"Tạm hoãn đồng bộ do lỗi cục bộ ({ex.GetType().Name}). LAN vẫn hoạt động.";
                if (!failing)
                {
                    // Once, not again every few seconds.
                    failing = true;
                    ServerLog.Error("CLOUD_SYNC_FAILED", $"Loi dong bo Cloud: {ex.GetType().Name}", ex);
                }
            }

            try
            {
                await Task.Delay(interval, _clock, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    public async Task<int> ProcessPendingBatchAsync(CancellationToken cancellationToken = default)
    {
        if (_client is null)
        {
            return 0;
        }

        int batchSize = _syncOptions?.BatchSize ?? 50;
        await using var db = new NetCafeDbContext(_dbOptions);

        List<SyncOutbox> pending = await db.SyncOutbox
            .Where(row => row.ProcessedAtUtc == null && row.AggregateType == MachineSyncOutboxRecorder.AggregateType)
            .OrderBy(row => row.CreatedAtUtc)
            .ThenBy(row => row.AggregateVersion)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        if (pending.Count == 0)
        {
            if (Volatile.Read(ref _isOnline) == 1)
            {
                _lastStatusMessage = "Đã đồng bộ đầy đủ với Supabase.";
            }

            return 0;
        }

        DateTimeOffset now = _clock.GetUtcNow();
        DateTime utcNow = now.UtcDateTime;

        // Determine highest version per AggregateId in this batch so older superseded
        // snapshots do not waste network calls or overwrite newer state.
        Dictionary<string, long> newestVersionByAggregate = pending
            .GroupBy(row => row.AggregateId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Max(item => item.AggregateVersion),
                StringComparer.Ordinal);

        int processedCount = 0;
        bool anyNetworkFailure = false;
        var syncedVersionsByComputer = new Dictionary<int, long>();

        // Process newest snapshot first per aggregate, or in version order; once the newest
        // version for a computer succeeds, older pending rows for that computer are superseded.
        foreach (IGrouping<string, SyncOutbox> group in pending.GroupBy(r => r.AggregateId, StringComparer.Ordinal))
        {
            long targetVersion = newestVersionByAggregate[group.Key];
            SyncOutbox newestRow = group
                .OrderByDescending(r => r.AggregateVersion)
                .ThenByDescending(r => r.CreatedAtUtc)
                .First();

            if (_nextRetryAt.TryGetValue(newestRow.Id, out DateTimeOffset retryAfter) && now < retryAfter)
            {
                continue;
            }

            MachineSyncEventPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<MachineSyncEventPayload>(newestRow.PayloadJson, JsonOptions);
            }
            catch (JsonException)
            {
                payload = null;
            }

            if (payload is null)
            {
                newestRow.ProcessedAtUtc = utcNow;
                newestRow.LastError = "Invalid payload JSON; skipped.";
                _nextRetryAt.TryRemove(newestRow.Id, out _);
                processedCount++;
                continue;
            }

            SupabaseSyncWriteResult writeResult = await _client.UpsertMachineStatusAsync(
                payload,
                newestRow.Id,
                cancellationToken);

            if (writeResult.IsSuccess)
            {
                foreach (SyncOutbox row in group)
                {
                    if (row.AggregateVersion <= targetVersion)
                    {
                        row.ProcessedAtUtc = utcNow;
                        row.LastError = null;
                        _nextRetryAt.TryRemove(row.Id, out _);
                        processedCount++;
                    }
                }

                syncedVersionsByComputer[payload.ComputerId] = payload.StatusVersion;
            }
            else
            {
                anyNetworkFailure = true;
                newestRow.AttemptCount += 1;
                newestRow.LastError = SanitizeError(writeResult.ErrorSummary);
                TimeSpan backoff = ComputeBackoff(newestRow.AttemptCount);
                _nextRetryAt[newestRow.Id] = now + backoff;
            }
        }

        if (syncedVersionsByComputer.Count > 0)
        {
            int[] computerIds = syncedVersionsByComputer.Keys.ToArray();
            List<Computer> computers = await db.Computers
                .Where(row => computerIds.Contains(row.Id))
                .ToListAsync(cancellationToken);
            foreach (Computer computer in computers)
            {
                computer.CloudSyncedAtUtc = utcNow;
            }

            Interlocked.Exchange(ref _lastSyncedTicks, now.UtcTicks);
        }

        await db.SaveChangesAsync(cancellationToken);

        if (anyNetworkFailure)
        {
            Volatile.Write(ref _isOnline, 0);
            _lastStatusMessage = "Mất kết nối tới Supabase; hàng đợi Outbox đang chờ thử lại. LAN vẫn hoạt động.";
        }
        else if (processedCount > 0)
        {
            Volatile.Write(ref _isOnline, 1);
            _lastStatusMessage = "Trực tuyến — đã đồng bộ trạng thái máy lên Supabase.";
        }

        return processedCount;
    }

    public async Task<CloudSyncStatusSummary> GetStatusSummaryAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = new NetCafeDbContext(_dbOptions);
        int pendingCount = await db.SyncOutbox
            .AsNoTracking()
            .CountAsync(row => row.ProcessedAtUtc == null, cancellationToken);
        int failedCount = await db.SyncOutbox
            .AsNoTracking()
            .CountAsync(row => row.ProcessedAtUtc == null && row.AttemptCount > 0, cancellationToken);

        DateTimeOffset? lastSynced = null;
        long ticks = Interlocked.Read(ref _lastSyncedTicks);
        if (ticks > 0)
        {
            lastSynced = new DateTimeOffset(ticks, TimeSpan.Zero);
        }
        else
        {
            DateTime? dbMaxSynced = await db.Computers
                .AsNoTracking()
                .MaxAsync(row => row.CloudSyncedAtUtc, cancellationToken);
            if (dbMaxSynced is not null)
            {
                lastSynced = new DateTimeOffset(DateTime.SpecifyKind(dbMaxSynced.Value, DateTimeKind.Utc));
            }
        }

        return new CloudSyncStatusSummary(
            IsConfigured: IsConfigured,
            IsOnline: IsConfigured && Volatile.Read(ref _isOnline) == 1,
            PendingOutboxCount: pendingCount,
            FailedOutboxCount: failedCount,
            LastSyncedAtUtc: lastSynced,
            StatusMessage: _lastStatusMessage);
    }

    public static TimeSpan ComputeBackoff(int attemptCount)
    {
        int clamped = Math.Clamp(attemptCount, 1, 7);
        int seconds = Math.Min(300, 5 * (1 << (clamped - 1)));
        return TimeSpan.FromSeconds(seconds);
    }

    private static string SanitizeError(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Cloud sync failed.";
        }

        string clean = raw.Trim();
        return clean.Length <= 500 ? clean : clean[..500];
    }
}
