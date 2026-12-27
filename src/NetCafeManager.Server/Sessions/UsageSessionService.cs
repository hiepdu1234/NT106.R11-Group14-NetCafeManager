using System.Data;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Server.Billing;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Server.Sync;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Sessions;

public sealed class UsageSessionService
{
    private const int MaxEndReasonLength = 30;

    private const string ServerRestartedReason = "ServerKhoiDongLai";

    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly decimal _hourlyRate;
    private readonly TimeProvider _timeProvider;

    public UsageSessionService(
        string connectionString,
        decimal hourlyRate,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (hourlyRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(hourlyRate));
        }

        _hourlyRate = hourlyRate;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
    }

    public Task<SessionResult<UsageSessionSummary>> StartAsync(
        AuthenticatedUser actor,
        VerifiedMachine machine,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => StartCoreAsync(actor, machine, cancellationToken),
            cancellationToken);

    private async Task<SessionResult<UsageSessionSummary>> StartCoreAsync(
        AuthenticatedUser actor,
        VerifiedMachine machine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(machine);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (actor.Role != UserRole.Client)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_CLIENT_REQUIRED",
                "Chỉ tài khoản khách hàng được bắt đầu phiên chơi.");
        }

        if (machine.ExpiresAt <= now)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_MACHINE_VERIFICATION_EXPIRED",
                "Xác thực máy trạm đã hết hạn.");
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await AcquireLockAsync(
            db,
            $"NetCafeManager:UsageSession:Account:{actor.Id:N}",
            cancellationToken);
        await AcquireLockAsync(
            db,
            $"NetCafeManager:UsageSession:Computer:{machine.ComputerId}",
            cancellationToken);
        await SqlConcurrency.LockAccountAsync(db, actor.Id, cancellationToken);
        await SqlConcurrency.LockComputerAsync(db, machine.ComputerId, cancellationToken);

        Account? account = await db.Accounts.SingleOrDefaultAsync(
            row => row.Id == actor.Id,
            cancellationToken);
        if (account is null ||
            !account.IsActive ||
            account.Role != nameof(UserRole.Client))
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_ACCOUNT_UNAVAILABLE",
                "Tài khoản không tồn tại hoặc đang bị khóa.");
        }

        if (account.Balance <= 0)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_INSUFFICIENT_BALANCE",
                "Tài khoản không đủ số dư để bắt đầu phiên.");
        }

        Computer? computer = await db.Computers.SingleOrDefaultAsync(
            row => row.Id == machine.ComputerId &&
                   row.Name == machine.MachineName,
            cancellationToken);
        if (computer is null || computer.KeyRevokedAtUtc is not null)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_COMPUTER_UNAVAILABLE",
                "Máy trạm không sẵn sàng để bắt đầu phiên.");
        }

        if (computer.DeviceType == MachineDeviceTypes.Administration)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_DEVICE_TYPE_MISMATCH",
                "Server đang ghi nhận máy này là máy quản trị, không mở được phiên chơi.");
        }

        if (computer.Status == ComputerStatuses.InUse)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_COMPUTER_BUSY",
                "Máy trạm đang có phiên sử dụng khác.");
        }

        if (computer.Status != ComputerStatuses.Available)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_COMPUTER_UNAVAILABLE",
                "Máy trạm không sẵn sàng để bắt đầu phiên.");
        }

        bool accountHasActiveSession = await db.UsageSessions.AnyAsync(
            row => row.AccountId == account.Id &&
                   row.EndedAtUtc == null &&
                   row.Status != UsageSessionStatuses.Ended,
            cancellationToken);
        if (accountHasActiveSession)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_ACCOUNT_ALREADY_ACTIVE",
                "Tài khoản đang sử dụng một máy khác.");
        }

        bool computerHasActiveSession = await db.UsageSessions.AnyAsync(
            row => row.ComputerId == computer.Id &&
                   row.EndedAtUtc == null &&
                   row.Status != UsageSessionStatuses.Ended,
            cancellationToken);
        if (computerHasActiveSession)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_COMPUTER_BUSY",
                "Máy trạm đang có phiên sử dụng khác.");
        }

        decimal appliedRate = _hourlyRate;
        SystemSettings? settings = await db.SystemSettings
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.SettingsId == 1, cancellationToken);
        if (settings is { DefaultHourlyRate: > 0m })
        {
            appliedRate = settings.DefaultHourlyRate;
        }

        var session = new UsageSession
        {
            ComputerId = computer.Id,
            AccountId = account.Id,
            StartedAtUtc = now.UtcDateTime,
            HourlyRateApplied = appliedRate,
            UsageCost = 0m,
            Status = UsageSessionStatuses.InUse
        };
        db.UsageSessions.Add(session);
        computer.Status = ComputerStatuses.InUse;
        // Paired before the server kept types: the first customer session decides.
        computer.DeviceType ??= MachineDeviceTypes.Client;
        computer.LastHeartbeatAtUtc = now.UtcDateTime;
        MachineSyncOutboxRecorder.StageChange(
            db,
            computer,
            now.UtcDateTime,
            eventType: "UsageSessionStarted",
            connectionStatus: MachineConnectionStatuses.Normal);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return SessionResult<UsageSessionSummary>.Success(
            ToSummary(session, computer, account),
            "Đã bắt đầu phiên sử dụng.");
    }

    public Task<SessionResult<UsageSessionSummary>> EndAsync(
        AuthenticatedUser actor,
        long sessionId,
        string? reason,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => EndCoreAsync(actor, sessionId, reason, cancellationToken),
            cancellationToken);

    private async Task<SessionResult<UsageSessionSummary>> EndCoreAsync(
        AuthenticatedUser actor,
        long sessionId,
        string? reason,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (sessionId <= 0)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_INVALID_ID",
                "Mã phiên không hợp lệ.");
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        UsageSession? session = await LockAndLoadAsync(db, sessionId, cancellationToken);
        if (session is null)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_NOT_FOUND",
                "Không tìm thấy phiên sử dụng.");
        }

        if (actor.Role != UserRole.Administrator && actor.Id != session.AccountId)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_FORBIDDEN",
                "Không được kết thúc phiên của tài khoản khác.");
        }

        if (session.EndedAtUtc is not null ||
            session.Status == UsageSessionStatuses.Ended)
        {
            return SessionResult<UsageSessionSummary>.Failure(
                "SESSION_ALREADY_ENDED",
                "Phiên sử dụng đã kết thúc.");
        }


        DateTimeOffset now = _timeProvider.GetUtcNow();
        CloseAndCharge(session, now, reason);
        session.Computer.Status = ComputerStatuses.Available;
        session.Computer.LastHeartbeatAtUtc = now.UtcDateTime;
        MachineSyncOutboxRecorder.StageChange(
            db,
            session.Computer,
            now.UtcDateTime,
            eventType: "UsageSessionEnded");

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return SessionResult<UsageSessionSummary>.Success(
            ToSummary(session, session.Computer, session.Account),
            "Đã kết thúc phiên và cập nhật số dư.");
    }

    /// <summary>Ends and charges the open session of an account that lost its rights.</summary>
    public async Task<int> EndForAccountAsync(
        Guid accountId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        List<long> sessionIds;
        await using (var db = new NetCafeDbContext(_options))
        {
            sessionIds = await db.UsageSessions
                .Where(row => row.AccountId == accountId &&
                              row.EndedAtUtc == null &&
                              row.Status != UsageSessionStatuses.Ended)
                .Select(row => row.Id)
                .ToListAsync(cancellationToken);
        }

        var owner = new AuthenticatedUser(accountId, string.Empty, UserRole.Client, 0m);
        int ended = 0;
        foreach (long sessionId in sessionIds)
        {
            if ((await EndAsync(owner, sessionId, reason,
            cancellationToken)).IsSuccess)
            {
                ended++;
            }
        }

        return ended;
    }

    /// <summary>
    /// Ends the sessions left open by a server that stopped while customers were playing.
    /// Nothing else closes them, and each one keeps its account and machine from logging in.
    /// Call it only once this process owns the server port and before it accepts a client:
    /// every open session then belongs to a connection that no longer exists.
    /// </summary>
    public async Task<int> EndInterruptedAsync(
        CancellationToken cancellationToken = default)
    {
        List<long> sessionIds;
        await using (var db = new NetCafeDbContext(_options))
        {
            sessionIds = await db.UsageSessions
                .Where(row => row.EndedAtUtc == null &&
                              row.Status != UsageSessionStatuses.Ended)
                .OrderBy(row => row.Id)
                .Select(row => row.Id)
                .ToListAsync(cancellationToken);
        }

        int ended = 0;
        foreach (long sessionId in sessionIds)
        {
            try
            {
                if (await SqlConcurrency.RetryAsync(
                        () => EndInterruptedCoreAsync(sessionId, cancellationToken),
                        cancellationToken))
                {
                    ended++;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // One damaged session must not keep the whole server from starting.
                ServerLog.Error(
                    "SESSION_NOT_CLOSED",
                    $"Loi dong phien #{sessionId} con treo: {ex.GetType().Name}",
                    ex,
                    ("session", sessionId));
            }
        }

        return ended;
    }

    private async Task<bool> EndInterruptedCoreAsync(
        long sessionId,
        CancellationToken cancellationToken)
    {
        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        UsageSession? session = await LockAndLoadAsync(db, sessionId,
            cancellationToken);
        if (session is null ||
            session.EndedAtUtc is not null ||
            session.Status == UsageSessionStatuses.Ended)
        {
            return false;
        }

        // The customer pays up to the last sign of life of the machine, not for the time
        // the server was down.
        DateTime utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        DateTime endedAtUtc = session.Computer.LastHeartbeatAtUtc ?? session.StartedAtUtc;
        if (endedAtUtc > utcNow)
        {
            endedAtUtc = utcNow;
        }

        if (endedAtUtc < session.StartedAtUtc)
        {
            endedAtUtc = session.StartedAtUtc;
        }

        CloseAndCharge(
            session,
            new DateTimeOffset(DateTime.SpecifyKind(endedAtUtc, DateTimeKind.Utc)),
            ServerRestartedReason);

        // The next handshake of the machine makes it available again. A lock set by an
        // administrator stays.
        if (session.Computer.Status is not (ComputerStatuses.Locked or
            ComputerStatuses.Maintenance or
            ComputerStatuses.Incident))
        {
            session.Computer.Status = ComputerStatuses.Disconnected;
        }

        MachineSyncOutboxRecorder.StageChange(
            db,
            session.Computer,
            utcNow,
            eventType: "UsageSessionEnded",
            connectionStatus: MachineConnectionStatuses.Disconnected);

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Takes every lock before loading the entities: the balance must be the latest
    /// committed one, because the new balance is computed from it.
    /// </summary>
    private static async Task<UsageSession?> LockAndLoadAsync(
        NetCafeDbContext db,
        long sessionId,
        CancellationToken cancellationToken)
    {
        await AcquireLockAsync(
            db,
            $"NetCafeManager:UsageSession:Session:{sessionId}",
            cancellationToken);
        var owner = await db.UsageSessions
            .AsNoTracking()
            .Where(row => row.Id == sessionId)
            .Select(row => new { row.AccountId, row.ComputerId })
            .SingleOrDefaultAsync(cancellationToken);
        if (owner is null)
        {
            return null;
        }

        await AcquireLockAsync(
            db,
            $"NetCafeManager:UsageSession:Account:{owner.AccountId:N}",
            cancellationToken);
        await AcquireLockAsync(
            db,
            $"NetCafeManager:UsageSession:Computer:{owner.ComputerId}",
            cancellationToken);
        await SqlConcurrency.LockAccountAsync(db, owner.AccountId, cancellationToken);
        await SqlConcurrency.LockComputerAsync(db, owner.ComputerId, cancellationToken);
        return await db.UsageSessions
            .Include(row => row.Account)
            .Include(row => row.Computer)
            .SingleOrDefaultAsync(row => row.Id == sessionId, cancellationToken);
    }

    private static void CloseAndCharge(
        UsageSession session,
        DateTimeOffset endedAt,
        string? reason)
    {
        DateTimeOffset startedAt = new(session.StartedAtUtc, TimeSpan.Zero);
        double elapsedMinutes = Math.Max(0d, (endedAt - startedAt).TotalMinutes);
        decimal billedMinutes = Math.Max(1m, (decimal)Math.Ceiling(elapsedMinutes));
        decimal calculatedCost = decimal.Round(
            session.HourlyRateApplied * billedMinutes / 60m,
            2,
            MidpointRounding.AwayFromZero);
        decimal chargedCost = Math.Min(session.Account.Balance, calculatedCost);

        session.Account.Balance -= chargedCost;
        // What the customer really paid; invoices and statistics add up this value.
        session.UsageCost = chargedCost;
        session.EndedAtUtc = endedAt.UtcDateTime;
        session.Status = UsageSessionStatuses.Ended;
        session.EndReason = chargedCost < calculatedCost
            ? "HetTien"
            : NormalizeReason(reason);
    }

    public async Task<UsageSessionSummary?> GetActiveAsync(
        AuthenticatedUser actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var db = new NetCafeDbContext(_options);
        UsageSession? session = await db.UsageSessions
            .AsNoTracking()
            .Include(row => row.Account)
            .Include(row => row.Computer)
            .SingleOrDefaultAsync(
                row => row.AccountId == actor.Id &&
                       row.EndedAtUtc == null &&
                       row.Status != UsageSessionStatuses.Ended,
                cancellationToken);
        return session is null
            ? null
            : ToSummary(session, session.Computer, session.Account);
    }

    public async Task<SessionBalanceStatus> EvaluateBalanceAsync(
        AuthenticatedUser actor,
        long sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (sessionId <= 0)
        {
            return NoActiveSession();
        }

        await using var db = new NetCafeDbContext(_options);
        UsageSession? session = await db.UsageSessions
            .AsNoTracking()
            .Include(row => row.Account)
            .SingleOrDefaultAsync(
                row => row.Id == sessionId &&
                       row.AccountId == actor.Id &&
                       row.EndedAtUtc == null &&
                       row.Status != UsageSessionStatuses.Ended,
                cancellationToken);
        if (session is null)
        {
            return NoActiveSession();
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset startedAt = new(session.StartedAtUtc, TimeSpan.Zero);
        decimal elapsedMinutes = Math.Max(
            1m,
            (decimal)Math.Ceiling(Math.Max(0d, (now - startedAt).TotalMinutes)));
        decimal projectedCost = decimal.Round(
            session.HourlyRateApplied * elapsedMinutes / 60m,
            2,
            MidpointRounding.AwayFromZero);
        decimal remaining = Math.Max(0m, session.Account.Balance - projectedCost);

        if (projectedCost >= session.Account.Balance)
        {
            SessionResult<UsageSessionSummary> ended = await EndAsync(
                actor,
                session.Id,
                "HetTien",
                cancellationToken);
            if (ended.IsSuccess || ended.ErrorCode == "SESSION_ALREADY_ENDED")
            {
                return new SessionBalanceStatus(
                    HasActiveSession: false,
                    ShouldWarn: true,
                    SessionEnded: true,
                    RemainingBalance: 0m,
                    EstimatedRemaining: TimeSpan.Zero,
                    Message: "Số dư đã hết. Server đã tự động kết thúc phiên sử dụng.",
                    WarningLevel: BalanceWarningLevels.Exhausted);
            }
        }

        BalanceWarningState warning = BalanceWarningEvaluator.Evaluate(
            remaining,
            session.HourlyRateApplied);
        return new SessionBalanceStatus(
            HasActiveSession: true,
            warning.ShouldWarn,
            SessionEnded: false,
            RemainingBalance: remaining,
            warning.EstimatedRemaining,
            warning.Message,
            warning.WarningLevel);
    }

    private static SessionBalanceStatus NoActiveSession() => new(
        HasActiveSession: false,
        ShouldWarn: false,
        SessionEnded: false,
        RemainingBalance: 0m,
        EstimatedRemaining: TimeSpan.Zero,
        Message: "Không có phiên sử dụng đang hoạt động.");

    private static Task<int> AcquireLockAsync(
        NetCafeDbContext db,
        string resource,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @LockResult int;
            EXEC @LockResult = sys.sp_getapplock
                @Resource = {resource},
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 5000;
            IF @LockResult < 0
                THROW 51002, N'Không thể khóa phiên sử dụng.', 1;
            """, cancellationToken);

    private static string NormalizeReason(string? reason)
    {
        string normalized = reason?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
        {
            return "DangXuat";
        }

        return normalized.Length <= MaxEndReasonLength
            ? normalized
            : normalized[..MaxEndReasonLength];
    }

    private static UsageSessionSummary ToSummary(
        UsageSession session,
        Computer computer,
        Account account) =>
        new(
            session.Id,
            computer.Id,
            computer.Name,
            account.Id,
            account.Username,
            new DateTimeOffset(session.StartedAtUtc, TimeSpan.Zero),
            session.EndedAtUtc is null
                ? null
                : new DateTimeOffset(session.EndedAtUtc.Value, TimeSpan.Zero),
            session.HourlyRateApplied,
            session.UsageCost,
            account.Balance,
            session.Status,
            session.EndReason);
}
