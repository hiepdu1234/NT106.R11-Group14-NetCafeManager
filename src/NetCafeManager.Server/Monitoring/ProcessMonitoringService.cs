using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Monitoring;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Monitoring;

public sealed class ProcessMonitoringService
{
    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<int, MachineSnapshotEntry> _snapshots = new();
    private readonly ConcurrentDictionary<(int ComputerId, int PolicyId), DateTimeOffset> _recentViolations = new();

    public ProcessMonitoringService(
        string connectionString,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<SessionResult<ProcessReportResponse>> ReportProcessesAsync(
        VerifiedMachine machine,
        AuthenticatedUser? currentUser,
        ProcessReportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (request is null || request.Processes is null)
        {
            return SessionResult<ProcessReportResponse>.Failure(
                "PROCESS_REPORT_INVALID",
                "Danh sách tiến trình gửi lên không hợp lệ.");
        }

        DateTimeOffset now = _clock.GetUtcNow();
        if (machine.ExpiresAt <= now)
        {
            return SessionResult<ProcessReportResponse>.Failure(
                "PROCESS_VERIFICATION_EXPIRED",
                "Xác thực máy trạm đã hết hạn.");
        }

        await using var db = new NetCafeDbContext(_options);
        Computer? computer = await db.Computers
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.Id == machine.ComputerId && row.Name == machine.MachineName,
                cancellationToken);
        if (computer is null || computer.KeyRevokedAtUtc is not null)
        {
            return SessionResult<ProcessReportResponse>.Failure(
                "PROCESS_MACHINE_UNAVAILABLE",
                "Máy trạm không hợp lệ hoặc khóa xác thực đã bị thu hồi.");
        }

        Guid? effectiveAccountId = currentUser?.Role == UserRole.Client ? currentUser.Id : null;
        string? effectiveUsername = currentUser?.Role == UserRole.Client ? currentUser.Username : null;
        if (effectiveAccountId is null)
        {
            var activeSession = await db.UsageSessions
                .AsNoTracking()
                .Where(row => row.ComputerId == computer.Id &&
                              row.EndedAtUtc == null &&
                              row.Status != UsageSessionStatuses.Ended)
                .Select(row => new { row.AccountId, row.Account.Username })
                .FirstOrDefaultAsync(cancellationToken);
            if (activeSession is not null)
            {
                effectiveAccountId = activeSession.AccountId;
                effectiveUsername = activeSession.Username;
            }
        }

        var sanitized = request.Processes
            .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.ProcessName))
            .Take(ProcessMonitoringDefaults.MaxProcessesPerReport)
            .Select(item => new SanitizedProcessItem(
                item.ProcessId,
                ProtectedProcessNames.ToCanonicalProcessFileName(item.ProcessName),
                ProtectedProcessNames.NormalizeExecutableName(item.ProcessName),
                Truncate(item.WindowTitle, 200)))
            .Where(item => item.NormalizedBaseName.Length > 0)
            .ToList();

        _snapshots[computer.Id] = new MachineSnapshotEntry(
            computer.Id,
            computer.Name,
            effectiveAccountId,
            effectiveUsername,
            now,
            sanitized);

        // Update action status if client reports terminating a previously detected blocked process
        if (request.LastActions is { Count: > 0 })
        {
            foreach (ReportedProcessAction action in request.LastActions.Take(20))
            {
                if (action is null || action.BlockPolicyId <= 0)
                {
                    continue;
                }

                PolicyViolation? latestViolation = await db.PolicyViolations
                    .Where(v => v.ComputerId == computer.Id && v.BlockPolicyId == action.BlockPolicyId)
                    .OrderByDescending(v => v.DetectedAtUtc)
                    .FirstOrDefaultAsync(cancellationToken);
                if (latestViolation is not null)
                {
                    latestViolation.ActionTaken = action.Terminated
                        ? ViolationActions.BlockedAndTerminated
                        : ViolationActions.TerminateFailed;
                }
            }
        }

        List<BlockPolicy> activePolicies = await db.BlockPolicies
            .AsNoTracking()
            .Where(row => row.Type == BlockPolicyTypes.Process && row.IsActive)
            .ToListAsync(cancellationToken);

        var policyByNormalizedName = new Dictionary<string, BlockPolicy>(StringComparer.OrdinalIgnoreCase);
        foreach (BlockPolicy policy in activePolicies)
        {
            string key = ProtectedProcessNames.NormalizeExecutableName(policy.Value);
            if (key.Length > 0)
            {
                policyByNormalizedName[key] = policy;
            }
        }

        var detected = new List<DetectedProcessViolation>();
        var matchedPoliciesThisCycle = new HashSet<int>();
        foreach (SanitizedProcessItem proc in sanitized)
        {
            if (!policyByNormalizedName.TryGetValue(proc.NormalizedBaseName, out BlockPolicy? policy) ||
                !matchedPoliciesThisCycle.Add(policy.Id))
            {
                continue;
            }

            bool isProtected = ProtectedProcessNames.IsProtected(proc.NormalizedBaseName);
            bool shouldTerminate = policy.Mode == BlockPolicyModes.BlockAndKill && !isProtected;
            string actionTaken = shouldTerminate
                ? ViolationActions.BlockedAndTerminated
                : ViolationActions.Warned;

            long violationId = 0;
            var dedupKey = (computer.Id, policy.Id);
            bool shouldInsertDbRow =
                !_recentViolations.TryGetValue(dedupKey, out DateTimeOffset lastLoggedAt) ||
                now - lastLoggedAt >= ProcessMonitoringDefaults.ViolationDeduplicationWindow;

            if (shouldInsertDbRow)
            {
                var violationEntity = new PolicyViolation
                {
                    ComputerId = computer.Id,
                    AccountId = effectiveAccountId,
                    BlockPolicyId = policy.Id,
                    DetectedValue = proc.CanonicalFileName,
                    DetectedAtUtc = now.UtcDateTime,
                    ActionTaken = actionTaken
                };
                db.PolicyViolations.Add(violationEntity);
                await db.SaveChangesAsync(cancellationToken);
                violationId = violationEntity.Id;
                _recentViolations[dedupKey] = now;
            }

            string warningMessage = shouldTerminate
                ? $"Phát hiện chương trình nằm trong danh sách chặn ({proc.CanonicalFileName}). Hệ thống đã ghi nhật ký vi phạm và yêu cầu đóng chương trình."
                : $"Cảnh báo: Chương trình {proc.CanonicalFileName} nằm trong danh sách hạn chế của phòng máy.";
            detected.Add(new DetectedProcessViolation(
                violationId,
                policy.Id,
                proc.CanonicalFileName,
                policy.Mode,
                shouldTerminate,
                warningMessage));
        }

        if (request.LastActions is { Count: > 0 })
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return SessionResult<ProcessReportResponse>.Success(
            new ProcessReportResponse(now, sanitized.Count, detected),
            "Đã cập nhật danh sách tiến trình máy trạm.");
    }

    public void ClearMachineSnapshot(int computerId) =>
        _snapshots.TryRemove(computerId, out _);

    public async Task<IReadOnlyList<ClientRunningProcessView>> ListSnapshotsAsync(
        AuthenticatedUser actor,
        int computerId = 0,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator(actor);
        await using var db = new NetCafeDbContext(_options);
        List<BlockPolicy> policies = await db.BlockPolicies
            .AsNoTracking()
            .Where(row => row.Type == BlockPolicyTypes.Process)
            .ToListAsync(cancellationToken);

        var policyLookup = new Dictionary<string, BlockPolicy>(StringComparer.OrdinalIgnoreCase);
        foreach (BlockPolicy policy in policies)
        {
            string norm = ProtectedProcessNames.NormalizeExecutableName(policy.Value);
            if (norm.Length > 0)
            {
                policyLookup[norm] = policy;
            }
        }

        var rows = new List<ClientRunningProcessView>();
        IEnumerable<MachineSnapshotEntry> targets = computerId > 0
            ? (_snapshots.TryGetValue(computerId, out MachineSnapshotEntry? single) ? [single] : [])
            : _snapshots.Values.OrderBy(entry => entry.ComputerName, StringComparer.OrdinalIgnoreCase);

        foreach (MachineSnapshotEntry snapshot in targets)
        {
            foreach (SanitizedProcessItem proc in snapshot.Processes
                .OrderByDescending(p => policyLookup.TryGetValue(p.NormalizedBaseName, out var bp) && bp.IsActive)
                .ThenBy(p => p.CanonicalFileName, StringComparer.OrdinalIgnoreCase))
            {
                policyLookup.TryGetValue(proc.NormalizedBaseName, out BlockPolicy? matched);
                bool isBlocked = matched is { IsActive: true };
                rows.Add(new ClientRunningProcessView(
                    snapshot.ComputerId,
                    snapshot.ComputerName,
                    snapshot.AccountId,
                    snapshot.Username,
                    proc.ProcessId,
                    proc.CanonicalFileName,
                    proc.WindowTitle,
                    isBlocked,
                    matched?.Mode,
                    matched?.Id,
                    snapshot.ReportedAt));
            }
        }

        return rows;
    }

    public async Task<IReadOnlyList<BlockPolicySummary>> ListPoliciesAsync(
        AuthenticatedUser actor,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator(actor);
        await using var db = new NetCafeDbContext(_options);
        return await db.BlockPolicies
            .AsNoTracking()
            .Where(row => row.Type == BlockPolicyTypes.Process)
            .OrderByDescending(row => row.IsActive)
            .ThenBy(row => row.Value)
            .Select(row => new BlockPolicySummary(
                row.Id,
                row.Type,
                row.Value,
                row.Mode,
                row.IsActive,
                row.CreatedByAccount.Username,
                new DateTimeOffset(row.CreatedAtUtc, TimeSpan.Zero)))
            .ToListAsync(cancellationToken);
    }

    public async Task<AdminResult<BlockPolicySummary>> SavePolicyAsync(
        AuthenticatedUser actor,
        SaveBlockPolicyRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return AdminResult<BlockPolicySummary>.Failure(
                "POLICY_FORBIDDEN",
                "Cần quyền Quản trị viên để chỉnh sửa danh sách chặn.");
        }

        if (request is null)
        {
            return AdminResult<BlockPolicySummary>.Failure(
                "POLICY_INVALID_INPUT",
                "Dữ liệu chính sách không hợp lệ.");
        }

        string canonicalName = ProtectedProcessNames.ToCanonicalProcessFileName(request.ProcessName);
        if (canonicalName.Length is 0 or > 255)
        {
            return AdminResult<BlockPolicySummary>.Failure(
                "POLICY_INVALID_NAME",
                "Tên chương trình không hợp lệ (ví dụ: cheatengine.exe).");
        }

        string mode = string.IsNullOrWhiteSpace(request.Mode)
            ? BlockPolicyModes.BlockAndKill
            : request.Mode.Trim();
        if (mode is not (BlockPolicyModes.BlockAndKill or BlockPolicyModes.WarnOnly))
        {
            return AdminResult<BlockPolicySummary>.Failure(
                "POLICY_INVALID_MODE",
                "Chế độ phải là 'Chan' hoặc 'CanhBao'.");
        }

        if (request.IsActive && ProtectedProcessNames.IsProtected(canonicalName))
        {
            return AdminResult<BlockPolicySummary>.Failure(
                "POLICY_PROTECTED_PROCESS",
                $"Không được phép chặn tiến trình hệ thống thiết yếu ({canonicalName}).");
        }

        await using var db = new NetCafeDbContext(_options);
        BlockPolicy? entity = null;
        if (request.PolicyId is > 0)
        {
            entity = await db.BlockPolicies
                .Include(row => row.CreatedByAccount)
                .SingleOrDefaultAsync(
                    row => row.Id == request.PolicyId.Value && row.Type == BlockPolicyTypes.Process,
                    cancellationToken);
            if (entity is null)
            {
                return AdminResult<BlockPolicySummary>.Failure(
                    "POLICY_NOT_FOUND",
                    "Không tìm thấy chính sách chặn.");
            }
        }
        else
        {
            entity = await db.BlockPolicies
                .Include(row => row.CreatedByAccount)
                .SingleOrDefaultAsync(
                    row => row.Type == BlockPolicyTypes.Process &&
                           row.Value == canonicalName,
                    cancellationToken);
        }

        DateTime nowUtc = _clock.GetUtcNow().UtcDateTime;
        if (entity is null)
        {
            Account admin = await db.Accounts.SingleAsync(row => row.Id == actor.Id, cancellationToken);
            entity = new BlockPolicy
            {
                Type = BlockPolicyTypes.Process,
                Value = canonicalName,
                Mode = mode,
                IsActive = request.IsActive,
                CreatedByAccountId = admin.Id,
                CreatedAtUtc = nowUtc,
                CreatedByAccount = admin
            };
            db.BlockPolicies.Add(entity);
        }
        else
        {
            entity.Value = canonicalName;
            entity.Mode = mode;
            entity.IsActive = request.IsActive;
        }

        await db.SaveChangesAsync(cancellationToken);
        return AdminResult<BlockPolicySummary>.Success(
            ToSummary(entity),
            entity.IsActive
                ? $"Đã đưa {canonicalName} vào danh sách bị chặn ({entity.Mode})."
                : $"Đã chuyển {canonicalName} sang danh sách được phép.");
    }

    public async Task<AdminResult<BlockPolicySummary>> TogglePolicyAsync(
        AuthenticatedUser actor,
        ToggleBlockPolicyRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return AdminResult<BlockPolicySummary>.Failure(
                "POLICY_FORBIDDEN",
                "Cần quyền Quản trị viên.");
        }

        if (request is null)
        {
            return AdminResult<BlockPolicySummary>.Failure(
                "POLICY_INVALID_INPUT",
                "Dữ liệu yêu cầu không hợp lệ.");
        }

        await using var db = new NetCafeDbContext(_options);
        BlockPolicy? existing = null;
        if (request.PolicyId is > 0)
        {
            existing = await db.BlockPolicies
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    row => row.Id == request.PolicyId.Value && row.Type == BlockPolicyTypes.Process,
                    cancellationToken);
        }

        string? targetName = !string.IsNullOrWhiteSpace(request.ProcessName)
            ? request.ProcessName
            : existing?.Value;
        string targetMode = !string.IsNullOrWhiteSpace(request.Mode)
            ? request.Mode!
            : existing?.Mode ?? BlockPolicyModes.BlockAndKill;

        return await SavePolicyAsync(
            actor,
            new SaveBlockPolicyRequest(existing?.Id, targetName, targetMode, request.IsActive),
            cancellationToken);
    }

    public async Task<IReadOnlyList<PolicyViolationSummary>> ListViolationsAsync(
        AuthenticatedUser actor,
        PolicyViolationFilterRequest? filter = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator(actor);
        int computerId = filter?.ComputerId ?? 0;
        int limit = Math.Clamp(filter?.Limit ?? 200, 1, 500);

        await using var db = new NetCafeDbContext(_options);
        return await db.PolicyViolations
            .AsNoTracking()
            .Where(row => computerId <= 0 || row.ComputerId == computerId)
            .OrderByDescending(row => row.DetectedAtUtc)
            .Take(limit)
            .Select(row => new PolicyViolationSummary(
                row.Id,
                row.ComputerId,
                row.Computer.Name,
                row.AccountId,
                row.Account != null ? row.Account.Username : null,
                row.BlockPolicyId,
                row.BlockPolicy.Mode,
                row.DetectedValue,
                row.ActionTaken,
                new DateTimeOffset(row.DetectedAtUtc, TimeSpan.Zero)))
            .ToListAsync(cancellationToken);
    }

    private static BlockPolicySummary ToSummary(BlockPolicy row) =>
        new(
            row.Id,
            row.Type,
            row.Value,
            row.Mode,
            row.IsActive,
            row.CreatedByAccount.Username,
            new DateTimeOffset(row.CreatedAtUtc, TimeSpan.Zero));

    private static void EnsureAdministrator(AuthenticatedUser actor)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            throw new UnauthorizedAccessException("Cần quyền Quản trị viên.");
        }
    }

    private static string? Truncate(string? value, int maxLength)
    {
        string trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return null;
        }

        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private sealed record SanitizedProcessItem(
        int ProcessId,
        string CanonicalFileName,
        string NormalizedBaseName,
        string? WindowTitle);

    private sealed record MachineSnapshotEntry(
        int ComputerId,
        string ComputerName,
        Guid? AccountId,
        string? Username,
        DateTimeOffset ReportedAt,
        IReadOnlyList<SanitizedProcessItem> Processes);
}
