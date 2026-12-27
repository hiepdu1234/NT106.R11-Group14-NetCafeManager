using System.Data;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Billing;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Server.Sync;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Machines;

public sealed class MachineAdministrationService
{
    private static readonly HashSet<string> EditableStatuses =
        new(StringComparer.Ordinal)
        {
            ComputerStatuses.Available,
            ComputerStatuses.Locked,
            ComputerStatuses.Maintenance,
            ComputerStatuses.Incident
        };

    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly TimeProvider _clock;

    public MachineAdministrationService(
        string connectionString,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<MachineStatusHistorySummary>> ListHistoryAsync(
        AuthenticatedUser actor,
        int computerId,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator(actor);
        if (computerId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(computerId));
        }

        await using var db = new NetCafeDbContext(_options);
        return await db.MachineStatusHistories
            .AsNoTracking()
            .Where(history => history.ComputerId == computerId)
            .OrderByDescending(history => history.ChangedAtUtc)
            .Take(200)
            .Select(history => new MachineStatusHistorySummary(
                history.Id,
                history.ComputerId,
                history.Computer.Name,
                history.PreviousStatus,
                history.NewStatus,
                history.Reason,
                history.AdministratorAccount.Username,
                new DateTimeOffset(history.ChangedAtUtc, TimeSpan.Zero)))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MachineAdminSummary>> ListAsync(
        AuthenticatedUser actor,
        CancellationToken cancellationToken = default)
    {
        EnsureAdministrator(actor);
        DateTime nowUtc = _clock.GetUtcNow().UtcDateTime;
        await using var db = new NetCafeDbContext(_options);

        var machines = await db.Computers
            .AsNoTracking()
            .OrderBy(machine => machine.Name)
            .Select(machine => new
            {
                machine.Id,
                machine.Name,
                machine.IpAddress,
                machine.MacAddress,
                machine.Status,
                machine.LastHeartbeatAtUtc,
                machine.MaintenanceReason,
                machine.ConnectionStatus,
                machine.StatusVersion,
                machine.UpdatedAtUtc,
                machine.CloudSyncedAtUtc,
                machine.DeviceType,
                HasProvisionedKey = machine.ProtectedKeyBase64 != null,
                IsKeyRevoked = machine.KeyRevokedAtUtc != null,
                ActiveSession = machine.UsageSessions.Where(session =>
                    session.EndedAtUtc == null &&
                    session.Status != UsageSessionStatuses.Ended)
                    .OrderByDescending(session => session.StartedAtUtc)
                    .Select(session => new
                    {
                        Username = session.Account.Username,
                        AccountBalance = session.Account.Balance,
                        session.StartedAtUtc,
                        session.HourlyRateApplied
                    })
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        var summaries = new List<MachineAdminSummary>(machines.Count);
        foreach (var machine in machines)
        {
            string? activeUsername = null;
            DateTimeOffset? sessionStartedAt = null;
            decimal? remainingBalance = null;
            TimeSpan? estimatedRemaining = null;
            string warningLevel = BalanceWarningLevels.None;

            if (machine.ActiveSession is { } active)
            {
                activeUsername = active.Username;
                sessionStartedAt = new DateTimeOffset(active.StartedAtUtc, TimeSpan.Zero);
                decimal billedMinutes = Math.Max(
                    1m,
                    (decimal)Math.Ceiling(Math.Max(0d, (nowUtc - active.StartedAtUtc).TotalMinutes)));
                decimal projectedCost = decimal.Round(
                    active.HourlyRateApplied * billedMinutes / 60m,
                    2,
                    MidpointRounding.AwayFromZero);
                decimal projectedRemaining = Math.Max(0m, active.AccountBalance - projectedCost);
                remainingBalance = projectedRemaining;
                if (active.HourlyRateApplied > 0m)
                {
                    BalanceWarningState warning = BalanceWarningEvaluator.Evaluate(
                        projectedRemaining,
                        active.HourlyRateApplied);
                    estimatedRemaining = warning.EstimatedRemaining;
                    warningLevel = warning.WarningLevel;
                }
            }

            summaries.Add(new MachineAdminSummary(
                machine.Id,
                machine.Name,
                machine.IpAddress,
                machine.MacAddress,
                machine.Status,
                machine.LastHeartbeatAtUtc == null
                    ? null
                    : new DateTimeOffset(machine.LastHeartbeatAtUtc.Value, TimeSpan.Zero),
                machine.MaintenanceReason,
                machine.ActiveSession is not null,
                machine.ConnectionStatus,
                machine.StatusVersion,
                machine.UpdatedAtUtc == null
                    ? null
                    : new DateTimeOffset(machine.UpdatedAtUtc.Value, TimeSpan.Zero),
                machine.CloudSyncedAtUtc == null
                    ? null
                    : new DateTimeOffset(machine.CloudSyncedAtUtc.Value, TimeSpan.Zero),
                machine.HasProvisionedKey,
                machine.IsKeyRevoked,
                activeUsername,
                sessionStartedAt,
                remainingBalance,
                estimatedRemaining,
                warningLevel,
                machine.DeviceType));
        }

        return summaries;
    }

    public Task<AdminResult<MachineAdminSummary>> SetStatusAsync(
        AuthenticatedUser actor,
        SetMachineStatusRequest request,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => SetStatusCoreAsync(actor, request, cancellationToken),
            cancellationToken);

    private async Task<AdminResult<MachineAdminSummary>> SetStatusCoreAsync(
        AuthenticatedUser actor,
        SetMachineStatusRequest request,
        CancellationToken cancellationToken)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return AdminResult<MachineAdminSummary>.Failure(
                "MACHINE_FORBIDDEN",
                "Chỉ quản trị viên được đổi trạng thái máy trạm.");
        }

        string status = request.Status?.Trim() ?? string.Empty;
        string? reason = string.IsNullOrWhiteSpace(request.Reason)
            ? null
            : request.Reason.Trim();
        if (request.ComputerId <= 0 || !EditableStatuses.Contains(status) || reason?.Length > 500)
        {
            return AdminResult<MachineAdminSummary>.Failure(
                "MACHINE_INVALID_INPUT",
                "Trạng thái hoặc lý do không hợp lệ. Lý do tối đa 500 ký tự.");
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await AcquireComputerLockAsync(
            db,
            request.ComputerId,
            cancellationToken);
        await SqlConcurrency.LockComputerAsync(db, request.ComputerId, cancellationToken);

        var machine = await db.Computers
            .Include(row => row.UsageSessions)
            .SingleOrDefaultAsync(row => row.Id == request.ComputerId, cancellationToken);
        if (machine is null)
        {
            return AdminResult<MachineAdminSummary>.Failure(
                "MACHINE_NOT_FOUND",
                "Không tìm thấy máy trạm.");
        }

        bool hasActiveSession = machine.UsageSessions.Any(session =>
            session.EndedAtUtc == null &&
            session.Status != UsageSessionStatuses.Ended);
        if (hasActiveSession)
        {
            return AdminResult<MachineAdminSummary>.Failure(
                "MACHINE_HAS_ACTIVE_SESSION",
                "Máy đang có khách. Hãy bấm Đăng xuất máy trước khi đổi trạng thái.");
        }

        string previousStatus = machine.Status;
        string? previousReason = machine.MaintenanceReason;
        string? newReason = status is ComputerStatuses.Maintenance or ComputerStatuses.Incident
            ? reason
            : null;
        if (previousStatus == status && previousReason == newReason)
        {
            await transaction.CommitAsync(cancellationToken);
            return AdminResult<MachineAdminSummary>.Success(
                ToSummary(machine),
                "Trạng thái máy không thay đổi.");
        }

        DateTime utcNow = _clock.GetUtcNow().UtcDateTime;
        machine.Status = status;
        machine.MaintenanceReason = newReason;
        db.MachineStatusHistories.Add(new MachineStatusHistory
        {
            ComputerId = machine.Id,
            AdministratorAccountId = actor.Id,
            PreviousStatus = previousStatus,
            NewStatus = status,
            Reason = newReason,
            ChangedAtUtc = utcNow
        });
        MachineSyncOutboxRecorder.StageChange(
            db,
            machine,
            utcNow,
            eventType: "MachineStatusUpdated");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return AdminResult<MachineAdminSummary>.Success(
            ToSummary(machine),
            "Đã đổi trạng thái máy trạm.");
    }

    private static MachineAdminSummary ToSummary(Computer machine) =>
        new(
                machine.Id,
                machine.Name,
                machine.IpAddress,
                machine.MacAddress,
                machine.Status,
                machine.LastHeartbeatAtUtc == null
                    ? null
                    : new DateTimeOffset(machine.LastHeartbeatAtUtc.Value, TimeSpan.Zero),
                machine.MaintenanceReason,
                false,
            machine.ConnectionStatus,
            machine.StatusVersion,
            machine.UpdatedAtUtc == null
                ? null
                : new DateTimeOffset(machine.UpdatedAtUtc.Value, TimeSpan.Zero),
            machine.CloudSyncedAtUtc == null
                ? null
                : new DateTimeOffset(machine.CloudSyncedAtUtc.Value, TimeSpan.Zero),
            machine.ProtectedKeyBase64 != null,
            machine.KeyRevokedAtUtc != null);

    private static Task<int> AcquireComputerLockAsync(
        NetCafeDbContext db,
        int computerId,
        CancellationToken cancellationToken)
    {
        string resource =
            $"NetCafeManager:UsageSession:Computer:{computerId}";
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @LockResult int;
            EXEC @LockResult = sys.sp_getapplock
                @Resource = {resource},
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 5000;
            IF @LockResult < 0
                THROW 51002, N'Could not lock the workstation state.', 1;
            """, cancellationToken);
    }

    private static void EnsureAdministrator(AuthenticatedUser actor)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            throw new UnauthorizedAccessException("Administrator role is required.");
        }
    }
}
