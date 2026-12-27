using System.Data;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Server.Sync;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Machines;

public sealed class MachineHeartbeatService
{
    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly TimeProvider _timeProvider;

    public MachineHeartbeatService(
        string connectionString,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<SessionResult<MachineHeartbeatAck>> RecordAsync(
        VerifiedMachine machine,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => RecordCoreAsync(machine, cancellationToken),
            cancellationToken);

    private async Task<SessionResult<MachineHeartbeatAck>> RecordCoreAsync(
        VerifiedMachine machine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(machine);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (machine.ExpiresAt <= now)
        {
            return SessionResult<MachineHeartbeatAck>.Failure(
                "HEARTBEAT_VERIFICATION_EXPIRED",
                "Xác thực máy trạm đã hết hạn.");
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await SqlConcurrency.LockComputerAsync(db, machine.ComputerId, cancellationToken);
        Computer? computer = await db.Computers.SingleOrDefaultAsync(
            row => row.Id == machine.ComputerId &&
                   row.Name == machine.MachineName,
            cancellationToken);
        if (computer is null)
        {
            return SessionResult<MachineHeartbeatAck>.Failure(
                "HEARTBEAT_MACHINE_NOT_FOUND",
                "Không tìm thấy máy trạm.");
        }

        if (computer.KeyRevokedAtUtc is not null)
        {
            return SessionResult<MachineHeartbeatAck>.Failure(
                "HEARTBEAT_KEY_REVOKED",
                "Khóa xác thực của máy trạm đã bị thu hồi.");
        }

        // Remotely locked, maintenance, or incident workstations keep their control
        // channel alive so they can render the lock/maintenance reason screen and
        // automatically unlock when an administrator restores Available status.
        bool stateChanged = computer.ConnectionStatus != MachineConnectionStatuses.Normal;
        computer.LastHeartbeatAtUtc = now.UtcDateTime;
        if (computer.Status == ComputerStatuses.Disconnected)
        {
            bool hasActiveSession = await db.UsageSessions.AnyAsync(
                row => row.ComputerId == computer.Id &&
                       row.EndedAtUtc == null &&
                       row.Status != UsageSessionStatuses.Ended,
                cancellationToken);
            computer.Status = hasActiveSession
                ? ComputerStatuses.InUse
                : ComputerStatuses.Available;
            stateChanged = true;
        }

        if (stateChanged)
        {
            MachineSyncOutboxRecorder.StageChange(
                db,
                computer,
                now.UtcDateTime,
                eventType: "MachineHeartbeatRecovered",
                connectionStatus: MachineConnectionStatuses.Normal);
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return SessionResult<MachineHeartbeatAck>.Success(
            new MachineHeartbeatAck(
                computer.Id,
                now,
                (int)HeartbeatDefaults.Interval.TotalSeconds,
                ComputerStatus: computer.Status,
                MaintenanceReason: computer.MaintenanceReason),
            "Server đã nhận heartbeat.");
    }

    public Task MarkDisconnectedAsync(
        VerifiedMachine machine,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            async () =>
            {
                await MarkDisconnectedCoreAsync(machine, cancellationToken);
                return true;
            },
            cancellationToken);

    private async Task MarkDisconnectedCoreAsync(
        VerifiedMachine machine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(machine);
        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await SqlConcurrency.LockComputerAsync(db, machine.ComputerId, cancellationToken);
        Computer? computer = await db.Computers.SingleOrDefaultAsync(
            row => row.Id == machine.ComputerId &&
                   row.Name == machine.MachineName,
            cancellationToken);
        if (computer is null)
        {
            return;
        }

        DateTime utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        bool statusChanged = false;
        if (computer.Status is not (ComputerStatuses.Locked or
            ComputerStatuses.Maintenance or
            ComputerStatuses.Incident))
        {
            statusChanged = computer.Status != ComputerStatuses.Disconnected;
            computer.Status = ComputerStatuses.Disconnected;
        }

        if (statusChanged || computer.ConnectionStatus != MachineConnectionStatuses.Disconnected)
        {
            MachineSyncOutboxRecorder.StageChange(
                db,
                computer,
                utcNow,
                eventType: "MachineDisconnected",
                connectionStatus: MachineConnectionStatuses.Disconnected);
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
