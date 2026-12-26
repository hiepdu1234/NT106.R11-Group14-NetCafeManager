using System.Data;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Server.Sync;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Machines;

public sealed class RemoteCommandService : IRemoteCommandDispatcher
{
    private static readonly HashSet<string> SupportedTypes =
        new(StringComparer.Ordinal)
        {
            RemoteCommandTypes.LockComputer,
            RemoteCommandTypes.UnlockComputer,
            RemoteCommandTypes.LogoutComputer,
            RemoteCommandTypes.ShutdownComputer,
            RemoteCommandTypes.RestartComputer
        };

    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly TimeProvider _clock;

    public RemoteCommandService(
        string connectionString,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _clock = clock ?? TimeProvider.System;
    }

    public Task<AdminResult<RemoteCommandSummary>> QueueAsync(
        AuthenticatedUser actor,
        QueueRemoteCommandRequest request,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => QueueCoreAsync(actor, request, cancellationToken),
            cancellationToken);

    private async Task<AdminResult<RemoteCommandSummary>> QueueCoreAsync(
        AuthenticatedUser actor,
        QueueRemoteCommandRequest request,
        CancellationToken cancellationToken)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return AdminResult<RemoteCommandSummary>.Failure(
                "COMMAND_FORBIDDEN",
                "Administrator role is required.");
        }

        string commandType = request.CommandType?.Trim() ?? string.Empty;
        if (request.ComputerId <= 0 || !SupportedTypes.Contains(commandType))
        {
            return AdminResult<RemoteCommandSummary>.Failure(
                "COMMAND_INVALID",
                "Remote command is invalid.");
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await AcquireLockAsync(db, request.ComputerId, cancellationToken);

        Computer? computer = await db.Computers
            .Include(row => row.UsageSessions)
            .SingleOrDefaultAsync(row => row.Id == request.ComputerId, cancellationToken);
        if (computer is null)
        {
            return AdminResult<RemoteCommandSummary>.Failure(
                "COMMAND_MACHINE_NOT_FOUND",
                "Không tìm thấy máy trạm.");
        }

        if (computer.Status is ComputerStatuses.Maintenance or ComputerStatuses.Incident &&
            commandType is not (RemoteCommandTypes.ShutdownComputer or RemoteCommandTypes.RestartComputer))
        {
            return AdminResult<RemoteCommandSummary>.Failure(
                "COMMAND_UNAVAILABLE",
                "Máy đang bảo trì hoặc gặp sự cố.");
        }

        bool hasActiveSession = computer.UsageSessions.Any(session =>
            session.EndedAtUtc == null &&
            session.Status != UsageSessionStatuses.Ended);
        if (commandType == RemoteCommandTypes.LogoutComputer && !hasActiveSession)
        {
            return AdminResult<RemoteCommandSummary>.Failure(
                "COMMAND_NO_SESSION",
                "Máy không có phiên sử dụng nào để kết thúc.");
        }

        if (commandType == RemoteCommandTypes.LockComputer &&
            computer.Status == ComputerStatuses.Locked)
        {
            return AdminResult<RemoteCommandSummary>.Failure(
                "COMMAND_ALREADY_LOCKED",
                "Máy đang bị khóa rồi.");
        }

        if (commandType == RemoteCommandTypes.UnlockComputer &&
            computer.Status != ComputerStatuses.Locked)
        {
            return AdminResult<RemoteCommandSummary>.Failure(
                "COMMAND_NOT_LOCKED",
                "Máy không ở trạng thái khóa.");
        }

        await ExpireAsync(db, computer.Id, cancellationToken);
        bool alreadyPending = await db.RemoteCommands.AnyAsync(
            row => row.ComputerId == computer.Id &&
                   (row.Status == RemoteCommandStatuses.Pending ||
                    row.Status == RemoteCommandStatuses.Sent ||
                    row.Status == RemoteCommandStatuses.Acknowledged),
            cancellationToken);
        if (alreadyPending)
        {
            return AdminResult<RemoteCommandSummary>.Failure(
                "COMMAND_ALREADY_PENDING",
                "Máy còn một lệnh chưa xong. Vui lòng chờ lệnh đó có kết quả hoặc hết hạn (2 phút).");
        }

        Account administrator = await db.Accounts.SingleAsync(
            row => row.Id == actor.Id,
            cancellationToken);
        var command = new RemoteCommand
        {
            Id = Guid.NewGuid(),
            ComputerId = computer.Id,
            AdministratorAccountId = administrator.Id,
            CommandType = commandType,
            Status = RemoteCommandStatuses.Pending,
            SentAtUtc = _clock.GetUtcNow().UtcDateTime,
            Computer = computer,
            AdministratorAccount = administrator
        };
        db.RemoteCommands.Add(command);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        string message = commandType switch
        {
            RemoteCommandTypes.LockComputer => "Đã xếp lệnh khóa màn hình máy trạm.",
            RemoteCommandTypes.UnlockComputer => "Đã xếp lệnh mở khóa màn hình máy trạm.",
            RemoteCommandTypes.LogoutComputer => "Đã xếp lệnh buộc đăng xuất máy trạm.",
            RemoteCommandTypes.ShutdownComputer => "Đã xếp lệnh tắt máy trạm từ xa.",
            RemoteCommandTypes.RestartComputer => "Đã xếp lệnh khởi động lại máy trạm từ xa.",
            _ => "Đã xếp lệnh."
        };
        if (computer.Status == ComputerStatuses.Disconnected)
        {
            message += " Máy đang mất kết nối; lệnh tự hủy nếu máy không nối lại trong 2 phút.";
        }

        return AdminResult<RemoteCommandSummary>.Success(
            ToSummary(command),
            message);
    }

    public async Task<IReadOnlyList<RemoteCommandSummary>> ListAsync(
        AuthenticatedUser actor,
        int computerId,
        CancellationToken cancellationToken = default)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            throw new UnauthorizedAccessException("Administrator role is required.");
        }

        await using var db = new NetCafeDbContext(_options);
        DateTime oldest = OldestLiveUtc();
        List<int> stale = await db.RemoteCommands
            .Where(row => (computerId <= 0 || row.ComputerId == computerId) &&
                          (row.Status == RemoteCommandStatuses.Pending ||
                           row.Status == RemoteCommandStatuses.Sent) &&
                          row.SentAtUtc < oldest)
            .Select(row => row.ComputerId)
            .Distinct()
            .ToListAsync(cancellationToken);
        foreach (int id in stale)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken);
            await AcquireLockAsync(db, id, cancellationToken);
            await ExpireAsync(db, id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return await db.RemoteCommands
            .AsNoTracking()
            .Where(row => computerId <= 0 || row.ComputerId == computerId)
            .OrderByDescending(row => row.SentAtUtc)
            .Take(200)
            .Select(row => new RemoteCommandSummary(
                row.Id,
                row.ComputerId,
                row.Computer.Name,
                row.AdministratorAccount.Username,
                row.CommandType,
                row.Status,
                new DateTimeOffset(row.SentAtUtc, TimeSpan.Zero),
                row.AcknowledgedAtUtc == null
                    ? null
                    : new DateTimeOffset(row.AcknowledgedAtUtc.Value, TimeSpan.Zero),
                row.CompletedAtUtc == null
                    ? null
                    : new DateTimeOffset(row.CompletedAtUtc.Value, TimeSpan.Zero),
                row.ErrorCode))
            .ToListAsync(cancellationToken);
    }

    public async Task<SessionResult<RemoteCommandPollResponse>> PollAsync(
        VerifiedMachine machine,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (machine.ExpiresAt <= _clock.GetUtcNow())
            return SessionResult<RemoteCommandPollResponse>.Failure(
                "COMMAND_VERIFICATION_EXPIRED", "Machine verification has expired.");

        await using var db = new NetCafeDbContext(_options);
        Computer? computer = await db.Computers.AsNoTracking().SingleOrDefaultAsync(
            row => row.Id == machine.ComputerId && row.Name == machine.MachineName,
            cancellationToken);
        if (computer is null)
            return SessionResult<RemoteCommandPollResponse>.Failure(
                "COMMAND_MACHINE_NOT_FOUND", "Machine was not found.");
        if (computer.KeyRevokedAtUtc is not null)
            return SessionResult<RemoteCommandPollResponse>.Failure(
                "COMMAND_KEY_REVOKED", "Machine key has been revoked.");

        // Polling must never update LastHeartbeatAtUtc or revive a disconnected
        // machine. Heartbeats remain the only source of connection liveness.
        // Maintenance & Incident statuses are returned directly with MaintenanceReason
        // so the Client immediately displays the fixed maintenance/incident lock screen.
        PendingRemoteCommand? command = await TakePendingAsync(machine, cancellationToken);
        return SessionResult<RemoteCommandPollResponse>.Success(
            new RemoteCommandPollResponse(command, computer.Status, computer.MaintenanceReason),
            "Command poll completed.");
    }

    public Task<PendingRemoteCommand?> TakePendingAsync(
        VerifiedMachine machine,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => TakePendingCoreAsync(machine, cancellationToken),
            cancellationToken);

    private async Task<PendingRemoteCommand?> TakePendingCoreAsync(
        VerifiedMachine machine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(machine);
        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await AcquireLockAsync(db, machine.ComputerId, cancellationToken);
        await ExpireAsync(db, machine.ComputerId, cancellationToken);

        RemoteCommand? command = await db.RemoteCommands
            .Where(row => row.ComputerId == machine.ComputerId &&
                          (row.Status == RemoteCommandStatuses.Pending ||
                           row.Status == RemoteCommandStatuses.Sent))
            .OrderBy(row => row.SentAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (command is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        command.Status = RemoteCommandStatuses.Sent;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new PendingRemoteCommand(
            command.Id,
            command.CommandType,
            command.Payload);
    }

    public Task<SessionResult<RemoteCommandSummary>> CompleteAsync(
        VerifiedMachine machine,
        RemoteCommandResultRequest request,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => CompleteCoreAsync(machine, request, cancellationToken),
            cancellationToken);

    private async Task<SessionResult<RemoteCommandSummary>> CompleteCoreAsync(
        VerifiedMachine machine,
        RemoteCommandResultRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (machine.ExpiresAt <= _clock.GetUtcNow())
            return SessionResult<RemoteCommandSummary>.Failure(
                "COMMAND_VERIFICATION_EXPIRED", "Machine verification has expired.");
        if (request.CommandId == Guid.Empty)
        {
            return SessionResult<RemoteCommandSummary>.Failure(
                "COMMAND_INVALID",
                "Remote command result is invalid.");
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await AcquireLockAsync(db, machine.ComputerId, cancellationToken);
        await SqlConcurrency.LockComputerAsync(db, machine.ComputerId, cancellationToken);

        RemoteCommand? command = await db.RemoteCommands
            .Include(row => row.Computer)
                .ThenInclude(row => row.UsageSessions)
            .Include(row => row.AdministratorAccount)
            .SingleOrDefaultAsync(
                row => row.Id == request.CommandId &&
                       row.ComputerId == machine.ComputerId,
                cancellationToken);
        if (command is null)
        {
            return SessionResult<RemoteCommandSummary>.Failure(
                "COMMAND_NOT_FOUND",
                "Remote command was not found for this machine.");
        }

        if (command.Computer.KeyRevokedAtUtc is not null)
        {
            return SessionResult<RemoteCommandSummary>.Failure(
                "COMMAND_KEY_REVOKED",
                "Machine key has been revoked.");
        }

        // The machine may have carried out the command and lost its connection before it could
        // say so. The late result then replaces the expiry, or the machine would stay locked
        // while the server believes it is free.
        bool expired = command is
        {
            Status: RemoteCommandStatuses.Failed,
            ErrorCode: RemoteCommandPollDefaults.ExpiredErrorCode
        };
        if (!expired &&
            command.Status is RemoteCommandStatuses.Succeeded or RemoteCommandStatuses.Failed)
        {
            await transaction.CommitAsync(cancellationToken);
            return SessionResult<RemoteCommandSummary>.Success(
                ToSummary(command),
                "Remote command result was already recorded.");
        }

        DateTime now = _clock.GetUtcNow().UtcDateTime;
        command.AcknowledgedAtUtc ??= now;
        command.Status = RemoteCommandStatuses.Acknowledged;

        bool activeSession = command.Computer.UsageSessions.Any(session =>
            session.EndedAtUtc == null &&
            session.Status != UsageSessionStatuses.Ended);
        bool requiresNoSession = command.CommandType is
            RemoteCommandTypes.LockComputer or
            RemoteCommandTypes.LogoutComputer or
            RemoteCommandTypes.ShutdownComputer or
            RemoteCommandTypes.RestartComputer;
        bool succeeded = request.Succeeded && (!requiresNoSession || !activeSession);
        bool computerMutated = false;

        if (succeeded)
        {
            string previousStatus = command.Computer.Status;
            if (command.CommandType == RemoteCommandTypes.LockComputer)
            {
                command.Computer.Status = ComputerStatuses.Locked;
                command.Computer.MaintenanceReason = null;
                if (previousStatus != ComputerStatuses.Locked)
                {
                    computerMutated = true;
                    db.MachineStatusHistories.Add(new MachineStatusHistory
                    {
                        ComputerId = command.ComputerId,
                        AdministratorAccountId = command.AdministratorAccountId,
                        PreviousStatus = previousStatus,
                        NewStatus = ComputerStatuses.Locked,
                        Reason = "Remote command: KhoaMay",
                        ChangedAtUtc = now
                    });
                }
            }
            else if (command.CommandType == RemoteCommandTypes.UnlockComputer &&
                     command.Computer.Status == ComputerStatuses.Locked)
            {
                command.Computer.Status = ComputerStatuses.Available;
                command.Computer.MaintenanceReason = null;
                computerMutated = true;
                db.MachineStatusHistories.Add(new MachineStatusHistory
                {
                    ComputerId = command.ComputerId,
                    AdministratorAccountId = command.AdministratorAccountId,
                    PreviousStatus = previousStatus,
                    NewStatus = ComputerStatuses.Available,
                    Reason = "Remote command: MoKhoaMay",
                    ChangedAtUtc = now
                });
            }
            else if (command.CommandType == RemoteCommandTypes.LogoutComputer &&
                     command.Computer.Status == ComputerStatuses.InUse)
            {
                command.Computer.Status = ComputerStatuses.Available;
                computerMutated = true;
            }
            else if (command.CommandType == RemoteCommandTypes.ShutdownComputer)
            {
                // Ở chế độ an toàn Demo (không tắt OS thật), kết nối TCP của Client vẫn sống ở màn hình đăng nhập;
                // đưa máy từ DangSuDung về Trong để khách có thể đăng nhập lại ngay mà không bị kẹt MatKetNoi 30s.
                // Nếu máy tắt OS thật, ngay khi socket đóng, MarkDisconnectedAsync của TcpServer sẽ ghi MatKetNoi.
                if (command.Computer.Status is ComputerStatuses.InUse or ComputerStatuses.Disconnected)
                {
                    command.Computer.Status = ComputerStatuses.Available;
                }

                computerMutated = previousStatus != command.Computer.Status;
                db.MachineStatusHistories.Add(new MachineStatusHistory
                {
                    ComputerId = command.ComputerId,
                    AdministratorAccountId = command.AdministratorAccountId,
                    PreviousStatus = previousStatus,
                    NewStatus = command.Computer.Status,
                    Reason = "Remote command: TatMay",
                    ChangedAtUtc = now
                });
            }
            else if (command.CommandType == RemoteCommandTypes.RestartComputer)
            {
                if (command.Computer.Status == ComputerStatuses.InUse)
                {
                    command.Computer.Status = ComputerStatuses.Available;
                    computerMutated = true;
                }
            }
        }

        if (computerMutated)
        {
            MachineSyncOutboxRecorder.StageChange(
                db,
                command.Computer,
                now,
                eventType: "RemoteCommandApplied");
        }

        command.CompletedAtUtc = now;
        command.Status = succeeded
            ? RemoteCommandStatuses.Succeeded
            : RemoteCommandStatuses.Failed;
        command.ErrorCode = succeeded
            ? null
            : (requiresNoSession && activeSession)
                ? "ACTIVESES"
                : NormalizeErrorCode(request.ErrorCode);

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return SessionResult<RemoteCommandSummary>.Success(
            ToSummary(command),
            succeeded
                ? "Remote command completed successfully."
                : "Remote command failed.");
    }

    private DateTime OldestLiveUtc() =>
        _clock.GetUtcNow().UtcDateTime - RemoteCommandPollDefaults.CommandLifetime;

    /// <summary>
    /// Closes the commands of a machine that waited too long. Without this a shutdown sent to
    /// a machine that is off would block every later command and run when somebody turns the
    /// machine on another day. Call it while holding the command lock of the machine.
    /// </summary>
    private Task<int> ExpireAsync(
        NetCafeDbContext db,
        int computerId,
        CancellationToken cancellationToken)
    {
        DateTime oldest = OldestLiveUtc();
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        return db.RemoteCommands
            .Where(row => row.ComputerId == computerId &&
                          (row.Status == RemoteCommandStatuses.Pending ||
                           row.Status == RemoteCommandStatuses.Sent) &&
                          row.SentAtUtc < oldest)
            .ExecuteUpdateAsync(
                row => row
                    .SetProperty(command => command.Status, RemoteCommandStatuses.Failed)
                    .SetProperty(command => command.ErrorCode, RemoteCommandPollDefaults.ExpiredErrorCode)
                    .SetProperty(command => command.CompletedAtUtc, now),
                cancellationToken);
    }

    private static string? NormalizeErrorCode(string? value)
    {
        string normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length == 0) return "CLIENTERR";
        return normalized.Length <= 10 ? normalized : normalized[..10];
    }

    private static Task<int> AcquireLockAsync(
        NetCafeDbContext db,
        int computerId,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @LockResult int;
            EXEC @LockResult = sys.sp_getapplock
                @Resource = {"NetCafeManager:RemoteCommand:Computer:" + computerId},
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 5000;
            IF @LockResult < 0
                THROW 51003, N'Cannot lock remote command queue.', 1;
            """, cancellationToken);

    private static RemoteCommandSummary ToSummary(RemoteCommand command) =>
        new(
            command.Id,
            command.ComputerId,
            command.Computer.Name,
            command.AdministratorAccount.Username,
            command.CommandType,
            command.Status,
            new DateTimeOffset(command.SentAtUtc, TimeSpan.Zero),
            command.AcknowledgedAtUtc == null
                ? null
                : new DateTimeOffset(command.AcknowledgedAtUtc.Value, TimeSpan.Zero),
            command.CompletedAtUtc == null
                ? null
                : new DateTimeOffset(command.CompletedAtUtc.Value, TimeSpan.Zero),
            command.ErrorCode);
}
