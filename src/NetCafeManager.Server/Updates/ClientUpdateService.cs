using System.Collections.Concurrent;
using System.Data;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Networking;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.Server.Updates;

/// <summary>
/// Decides which machine gets which client package and remembers how it went. A machine can
/// only fetch the package an administrator chose for it, and only while that is still open.
/// </summary>
internal sealed partial class ClientUpdateService
{
    internal const string NotOpenCode = "UPDATE_NOT_OPEN";
    private const int MaxMachines = 500;
    private const int ParallelDownloads = 5;
    private const int RetryAfterSeconds = 10;
    private static readonly TimeSpan LongestDelay = TimeSpan.FromDays(30);

    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly ClientReleaseStore _releases;
    private readonly MachineConnectionRegistry _connections;
    private readonly TimeProvider _clock;
    private readonly DownloadSlots _slots;

    // Filled when the machine asks for its offer, so that the many pieces need no query.
    private readonly ConcurrentDictionary<int, (long RolloutId, ClientRelease Release)> _downloads = new();

    internal ClientUpdateService(
        string connectionString,
        ClientReleaseStore releases,
        MachineConnectionRegistry connections,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>().UseSqlServer(connectionString).Options;
        _releases = releases;
        _connections = connections;
        _clock = clock ?? TimeProvider.System;
        _slots = new DownloadSlots(ParallelDownloads, _clock);
    }

    // ------------------------------------------------------------------ machines

    internal async Task<UpdateOffer?> CheckAsync(VerifiedMachine machine, CancellationToken cancellationToken)
    {
        await using var db = new NetCafeDbContext(_options);
        var open = await db.ClientRolloutMachines.AsNoTracking()
            .Where(row => row.ComputerId == machine.ComputerId && OpenStates.Contains(row.State))
            .Select(row => new { row.RolloutId, row.Rollout.Version, row.Rollout.PackageSha256, row.Rollout.NotBeforeUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (open is null)
        {
            _downloads.TryRemove(machine.ComputerId, out _);
            return null;
        }

        if (await _releases.FindAsync(open.Version, open.PackageSha256, cancellationToken) is not { } release)
        {
            await ReportAsync(
                machine,
                new UpdateReport(open.RolloutId, UpdateStates.Failed, ErrorCode: UpdateErrors.PackageMissing),
                cancellationToken);
            return null;
        }

        _downloads[machine.ComputerId] = (open.RolloutId, release);
        double wait = open.NotBeforeUtc is { } time
            ? Math.Ceiling((time - _clock.GetUtcNow().UtcDateTime).TotalSeconds)
            : 0;
        return new UpdateOffer(open.RolloutId, release.Signed, (int)Math.Clamp(wait, 0, int.MaxValue));
    }

    internal async Task<SessionResult<UpdateChunk>> ReadAsync(
        VerifiedMachine machine,
        UpdateDownloadRequest request,
        CancellationToken cancellationToken)
    {
        if (!_downloads.TryGetValue(machine.ComputerId, out var download) || download.RolloutId != request.RolloutId)
        {
            return NotOpen<UpdateChunk>();
        }

        long total = download.Release.Manifest.PackageBytes;
        if (request.Offset < 0 || request.Offset >= total)
        {
            return SessionResult<UpdateChunk>.Failure("UPDATE_INVALID_REQUEST", "Vị trí tải không hợp lệ.");
        }

        if (!_slots.TryUse(machine.ComputerId))
        {
            return SessionResult<UpdateChunk>.Success(new UpdateChunk([], RetryAfterSeconds), "Đang có đủ máy tải, vui lòng chờ.");
        }

        byte[] data = new byte[Math.Min(UpdateChunk.MaxBytes, total - request.Offset)];
        try
        {
            using Microsoft.Win32.SafeHandles.SafeFileHandle file = File.OpenHandle(
                download.Release.PackagePath, options: FileOptions.Asynchronous);
            int read = 0;
            while (read < data.Length)
            {
                int count = await RandomAccess.ReadAsync(file, data.AsMemory(read), request.Offset + read, cancellationToken);
                if (count == 0)
                {
                    throw new EndOfStreamException();
                }

                read += count;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Error("UPDATE_PACKAGE_UNREADABLE", $"Khong doc duoc goi cap nhat: {ex.GetType().Name}", ex);
            return SessionResult<UpdateChunk>.Failure(UpdateErrors.PackageMissing, UpdateErrors.Describe(UpdateErrors.PackageMissing));
        }

        if (request.Offset + data.Length == total)
        {
            _slots.Leave(machine.ComputerId);
        }

        return SessionResult<UpdateChunk>.Success(new UpdateChunk(data), "OK");
    }

    /// <summary>Fails when the rollout was cancelled, replaced or already finished for this machine.</summary>
    internal async Task<SessionResult<UpdateReport>> ReportAsync(
        VerifiedMachine machine,
        UpdateReport report,
        CancellationToken cancellationToken)
    {
        if (!ReportedStates.Contains(report.State ?? string.Empty) ||
            report.Percent is < 0 or > 100 ||
            (report.ErrorCode is not null && !ErrorCode().IsMatch(report.ErrorCode)))
        {
            return SessionResult<UpdateReport>.Failure("UPDATE_INVALID_REQUEST", "Báo cáo cập nhật không hợp lệ.");
        }

        // One statement, so that it cannot cross with a cancellation.
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        int changed = await SqlConcurrency.RetryAsync(
            async () =>
            {
                await using var db = new NetCafeDbContext(_options);
                return await db.ClientRolloutMachines
                    .Where(row => row.ComputerId == machine.ComputerId &&
                                  row.RolloutId == report.RolloutId &&
                                  OpenStates.Contains(row.State))
                    .ExecuteUpdateAsync(
                        row => row
                            .SetProperty(item => item.State, report.State)
                            .SetProperty(item => item.Percent, (byte)report.Percent)
                            .SetProperty(item => item.ErrorCode, report.ErrorCode)
                            .SetProperty(item => item.ChangedAtUtc, now),
                        cancellationToken);
            },
            cancellationToken);
        if (changed == 0)
        {
            return NotOpen<UpdateReport>();
        }

        if (report.State != UpdateStates.Downloading)
        {
            ServerLog.Write(
                report.State is UpdateStates.Failed or UpdateStates.RolledBack ? LogLevel.Warning : LogLevel.Info,
                "UPDATE_STATE",
                $"Cap nhat may {machine.MachineName}: {report.State} {report.ErrorCode}".TrimEnd() + ".",
                null,
                ("rollout", report.RolloutId),
                ("state", report.State),
                ("code", report.ErrorCode));
        }

        return SessionResult<UpdateReport>.Success(report, "Đã ghi nhận.");
    }

    // ------------------------------------------------------------------ administrator

    internal async Task<UpdateOverview> GetOverviewAsync(AuthenticatedUser actor, CancellationToken cancellationToken)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            throw new UnauthorizedAccessException("Administrator role is required.");
        }

        await using var db = new NetCafeDbContext(_options);
        var machines = await db.Computers.AsNoTracking()
            .OrderBy(computer => computer.Name)
            .Select(computer => new
            {
                computer.Id,
                computer.Name,
                computer.DeviceType,
                computer.ProgramVersion,
                Newest = computer.Rollouts
                    .OrderByDescending(row => row.RolloutId)
                    .Select(row => new
                    {
                        row.RolloutId, row.State, row.Percent, row.ErrorCode, row.ChangedAtUtc,
                        row.Rollout.Version, row.Rollout.NotBeforeUtc, row.Rollout.AdministratorAccount.Username
                    })
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);
        return new UpdateOverview(
            _releases.Directory,
            await _releases.ListAsync(cancellationToken),
            [.. machines.Select(machine =>
            {
                TcpConnectionContext? connection = _connections.NewestOf(machine.Id);
                return new MachineUpdateSummary(
                    machine.Id,
                    machine.Name,
                    machine.DeviceType,
                    connection is null ? machine.ProgramVersion : connection.ProgramVersion,
                    connection is not null,
                    CanUpdate(connection, machine.ProgramVersion),
                    machine.Newest?.RolloutId,
                    machine.Newest?.Version,
                    machine.Newest?.State,
                    machine.Newest?.Percent ?? 0,
                    machine.Newest?.ErrorCode,
                    AsUtc(machine.Newest?.NotBeforeUtc),
                    AsUtc(machine.Newest?.ChangedAtUtc),
                    machine.Newest?.Username);
            })]);
    }

    /// <summary>Value: the names of the machines.</summary>
    internal async Task<AdminResult<IReadOnlyList<string>>> StartAsync(
        AuthenticatedUser actor,
        StartUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return Refuse("UPDATE_FORBIDDEN", "Cần quyền quản trị viên.");
        }

        List<int> ids = [.. (request.ComputerIds ?? []).Distinct().Take(MaxMachines + 1)];
        if (ids.Count is 0 or > MaxMachines)
        {
            return Refuse("UPDATE_NO_MACHINE", "Hãy chọn ít nhất một máy.");
        }

        DateTimeOffset now = _clock.GetUtcNow();
        if (request.NotBefore > now + LongestDelay)
        {
            return Refuse("UPDATE_TOO_LATE", $"Chỉ hẹn được trong vòng {LongestDelay.TotalDays:0} ngày tới.");
        }

        if (UpdateVersions.TryParse(request.Version) is null ||
            await _releases.FindAsync(request.Version!, null, cancellationToken) is not { } release)
        {
            return Refuse(UpdateErrors.PackageMissing, "Trên Server không có gói hợp lệ của phiên bản này.");
        }

        // Two administrators at the same moment meet at the index of unfinished rows.
        AdminResult<IReadOnlyList<string>> result = await SqlConcurrency.RetryAsync(
            () => StoreAsync(actor, release.Manifest, ids, request.NotBefore > now ? request.NotBefore : null, now, cancellationToken),
            cancellationToken,
            retryDuplicateKey: true);
        if (result.IsSuccess)
        {
            Forget(ids);
            ServerLog.Info(
                "UPDATE_REQUESTED",
                $"Gui ban {release.Manifest.Version} cho {ids.Count} may.",
                ("version", release.Manifest.Version),
                ("machines", ids.Count));
        }

        return result;
    }

    private async Task<AdminResult<IReadOnlyList<string>>> StoreAsync(
        AuthenticatedUser actor,
        UpdateManifest manifest,
        List<int> ids,
        DateTimeOffset? notBefore,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var db = new NetCafeDbContext(_options);
        var machines = await db.Computers.AsNoTracking()
            .Where(computer => ids.Contains(computer.Id))
            .OrderBy(computer => computer.Name)
            .Select(computer => new { computer.Id, computer.Name, computer.ProgramVersion })
            .ToListAsync(cancellationToken);
        if (machines.Count != ids.Count)
        {
            return Refuse("UPDATE_MACHINE_NOT_FOUND", "Có máy không còn trong danh sách. Hãy làm mới rồi chọn lại.");
        }

        string[] tooOld = [.. machines
            .Where(machine => !CanUpdate(_connections.NewestOf(machine.Id), machine.ProgramVersion))
            .Select(machine => machine.Name)];
        if (tooOld.Length > 0)
        {
            return Refuse(
                "UPDATE_CLIENT_TOO_OLD",
                $"Phần mềm trên {string.Join(", ", tooOld)} chưa biết tự cập nhật. Hãy cài tay bản " +
                $"{UpdateVersions.FirstWithUpdates} trở lên một lần.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await CloseAsync(db, ids, OpenStates, now, cancellationToken);
        var rollout = new ClientRollout
        {
            Version = manifest.Version,
            PackageSha256 = manifest.PackageSha256,
            NotBeforeUtc = notBefore?.UtcDateTime,
            AdministratorAccountId = actor.Id,
            CreatedAtUtc = now.UtcDateTime
        };
        foreach (int id in ids)
        {
            rollout.Machines.Add(new ClientRolloutMachine
            {
                ComputerId = id,
                State = UpdateStates.Waiting,
                ChangedAtUtc = now.UtcDateTime
            });
        }

        db.ClientRollouts.Add(rollout);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AdminResult<IReadOnlyList<string>>.Success(
            [.. machines.Select(machine => machine.Name)],
            $"Đã gửi bản {manifest.Version} cho {ids.Count} máy.");
    }

    /// <summary>Value: how many machines. One that is already installing goes on.</summary>
    internal async Task<AdminResult<int>> CancelAsync(
        AuthenticatedUser actor,
        CancelUpdateRequest request,
        CancellationToken cancellationToken)
    {
        List<int> ids = [.. (request.ComputerIds ?? []).Distinct().Take(MaxMachines + 1)];
        if (!AdministratorGuard.IsAdministrator(actor) || ids.Count is 0 or > MaxMachines)
        {
            return AdminResult<int>.Failure("UPDATE_NO_MACHINE", "Hãy chọn ít nhất một máy.");
        }

        DateTimeOffset now = _clock.GetUtcNow();
        (int count, List<string> names) = await SqlConcurrency.RetryAsync(
            async () =>
            {
                await using var db = new NetCafeDbContext(_options);
                List<string> open = await db.ClientRolloutMachines.AsNoTracking()
                    .Where(row => ids.Contains(row.ComputerId) && CancellableStates.Contains(row.State))
                    .OrderBy(row => row.Computer.Name)
                    .Select(row => row.Computer.Name)
                    .ToListAsync(cancellationToken);
                return (await CloseAsync(db, ids, CancellableStates, now, cancellationToken), open);
            },
            cancellationToken);
        if (count == 0)
        {
            return AdminResult<int>.Failure(NotOpenCode, "Máy không có bản cập nhật nào còn hủy được.");
        }

        Forget(ids);
        ServerLog.Info("UPDATE_CANCELLED", $"Huy cap nhat cua {count} may.", ("machines", count));
        return AdminResult<int>.Success(count, $"Đã hủy cập nhật của {count} máy: {string.Join(", ", names)}.");
    }

    private static Task<int> CloseAsync(
        NetCafeDbContext db,
        List<int> ids,
        List<string> states,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        db.ClientRolloutMachines
            .Where(row => ids.Contains(row.ComputerId) && states.Contains(row.State))
            .ExecuteUpdateAsync(
                row => row
                    .SetProperty(item => item.State, UpdateStates.Cancelled)
                    .SetProperty(item => item.ChangedAtUtc, now.UtcDateTime),
                cancellationToken);

    private void Forget(List<int> ids)
    {
        foreach (int id in ids)
        {
            _downloads.TryRemove(id, out _);
            _slots.Leave(id);
        }
    }

    // What the open connection says counts. For a machine that is off only its last version is
    // known, and one that was never seen gets the benefit of the doubt.
    private static bool CanUpdate(TcpConnectionContext? connection, string? lastVersion) =>
        connection is not null
            ? connection.Capabilities.Contains(ProtocolCapabilities.SignedUpdate)
            : lastVersion is null || UpdateVersions.TryParse(lastVersion) >= UpdateVersions.FirstWithUpdates;

    private static readonly List<string> OpenStates =
        [UpdateStates.Waiting, UpdateStates.Downloading, UpdateStates.Ready, UpdateStates.Installing];

    private static readonly List<string> CancellableStates =
        [UpdateStates.Waiting, UpdateStates.Downloading, UpdateStates.Ready];

    private static readonly HashSet<string> ReportedStates = new(StringComparer.Ordinal)
    {
        UpdateStates.Downloading, UpdateStates.Ready, UpdateStates.Installing,
        UpdateStates.Succeeded, UpdateStates.Failed, UpdateStates.RolledBack
    };

    private static DateTimeOffset? AsUtc(DateTime? value) =>
        value is { } time ? new DateTimeOffset(time, TimeSpan.Zero) : null;

    private static SessionResult<T> NotOpen<T>() =>
        SessionResult<T>.Failure(NotOpenCode, "Bản cập nhật này đã bị hủy, đã được thay hoặc đã xong.");

    private static AdminResult<IReadOnlyList<string>> Refuse(string code, string message) =>
        AdminResult<IReadOnlyList<string>>.Failure(code, message);

    [GeneratedRegex("^[A-Z0-9_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorCode();
}
