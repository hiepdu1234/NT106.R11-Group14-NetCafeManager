using System.Data;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Billing;

public sealed class BalanceRefundService
{
    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly TimeProvider _timeProvider;

    public BalanceRefundService(
        string connectionString,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<BillingResult<BalanceRefundReceipt>> RefundAllAndCloseAsync(
        AuthenticatedUser actor,
        BalanceRefundRequest request,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => RefundAllAndCloseCoreAsync(actor, request, cancellationToken),
            cancellationToken);

    private async Task<BillingResult<BalanceRefundReceipt>> RefundAllAndCloseCoreAsync(
        AuthenticatedUser actor,
        BalanceRefundRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(request);

        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return Failure(
                "REFUND_FORBIDDEN",
                "Chỉ quản trị viên được hoàn tiền và đóng tài khoản.");
        }

        string method = request.Method?.Trim() ?? string.Empty;
        string reason = request.Reason?.Trim() ?? string.Empty;
        if (request.CommandId == Guid.Empty || request.CustomerId == Guid.Empty)
        {
            return Failure(
                "REFUND_INVALID_REQUEST",
                "Mã yêu cầu hoặc tài khoản khách hàng không hợp lệ.");
        }

        if (!RefundMethods.IsSupported(method))
        {
            return Failure(
                "REFUND_INVALID_METHOD",
                "Phương thức hoàn tiền phải là tiền mặt hoặc chuyển khoản.");
        }

        if (reason.Length is 0 or > 500)
        {
            return Failure(
                "REFUND_INVALID_REASON",
                "Hãy nhập lý do hoàn tiền, tối đa 500 ký tự.");
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        await AcquireLockAsync(
            db,
            $"NetCafeManager:Refund:Command:{request.CommandId:N}",
            cancellationToken);
        await AcquireLockAsync(
            db,
            $"NetCafeManager:Refund:Account:{request.CustomerId:N}",
            cancellationToken);
        await SqlConcurrency.LockAccountAsync(db, request.CustomerId, cancellationToken);

        BalanceRefund? previous = await db.BalanceRefunds
            .Include(row => row.Account)
            .SingleOrDefaultAsync(
                row => row.CommandId == request.CommandId,
                cancellationToken);
        if (previous is not null)
        {
            if (previous.AccountId != request.CustomerId ||
                previous.PerformedByAccountId != actor.Id ||
                previous.Method != method ||
                previous.Reason != reason)
            {
                return Failure(
                    "REFUND_COMMAND_CONFLICT",
                    "Mã yêu cầu đã được dùng cho một giao dịch khác.");
            }

            return BillingResult<BalanceRefundReceipt>.Success(
                ToReceipt(previous),
                "Yêu cầu đã được xử lý trước đó; hệ thống trả lại kết quả cũ.");
        }

        Account? administrator = await db.Accounts.SingleOrDefaultAsync(
            account => account.Id == actor.Id &&
                       account.Role == nameof(UserRole.Administrator) &&
                       account.IsActive,
            cancellationToken);
        if (administrator is null)
        {
            return Failure(
                "REFUND_ADMIN_NOT_FOUND",
                "Tài khoản quản trị viên không còn hợp lệ.");
        }

        Account? customer = await db.Accounts.SingleOrDefaultAsync(
            account => account.Id == request.CustomerId &&
                       account.Role == nameof(UserRole.Client),
            cancellationToken);
        if (customer is null)
        {
            return Failure(
                "REFUND_CUSTOMER_NOT_FOUND",
                "Không tìm thấy tài khoản khách hàng.");
        }

        if (!customer.IsActive)
        {
            return Failure(
                "REFUND_CUSTOMER_INACTIVE",
                "Tài khoản khách hàng đã bị khóa hoặc đã đóng.");
        }

        bool hasActiveSession = await db.UsageSessions.AnyAsync(
            session => session.AccountId == customer.Id &&
                       session.EndedAtUtc == null &&
                       session.Status != UsageSessionStatuses.Ended,
            cancellationToken);
        if (hasActiveSession)
        {
            return Failure(
                "REFUND_ACTIVE_SESSION",
                "Phải kết thúc phiên sử dụng trước khi hoàn tiền.");
        }

        if (customer.Balance <= 0m)
        {
            return Failure(
                "REFUND_NO_BALANCE",
                "Tài khoản không còn số dư để hoàn.");
        }

        decimal balanceBefore = customer.Balance;
        customer.Balance = 0m;
        customer.IsActive = false;

        var refund = new BalanceRefund
        {
            CommandId = request.CommandId,
            AccountId = customer.Id,
            Account = customer,
            Amount = balanceBefore,
            BalanceBefore = balanceBefore,
            BalanceAfter = 0m,
            PerformedByAccountId = administrator.Id,
            PerformedByAccount = administrator,
            Method = method,
            Reason = reason,
            CreatedAtUtc = _timeProvider.GetUtcNow().UtcDateTime
        };
        db.BalanceRefunds.Add(refund);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (!SqlConcurrency.IsLockConflict(ex))
        {
            ServerLog.Error("DATABASE_WRITE_FAILED", "Khong ghi duoc giao dich hoan tien.", ex);
            return Failure(
                "REFUND_SAVE_FAILED",
                "Không ghi nhận được giao dịch hoàn tiền. Hãy kiểm tra và thử lại.");
        }

        return BillingResult<BalanceRefundReceipt>.Success(
            ToReceipt(refund),
            "Đã hoàn toàn bộ số dư và đóng tài khoản khách hàng.");
    }

    public async Task<IReadOnlyList<BalanceRefundHistoryItem>> GetHistoryAsync(
        AuthenticatedUser actor,
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        bool canRead = AdministratorGuard.IsAdministrator(actor) ||
                       actor.Id == customerId;
        if (!canRead)
        {
            throw new UnauthorizedAccessException(
                "Không được xem lịch sử hoàn tiền của tài khoản khác.");
        }

        await using var db = new NetCafeDbContext(_options);
        return await db.BalanceRefunds
            .AsNoTracking()
            .Where(row => row.AccountId == customerId)
            .OrderByDescending(row => row.CreatedAtUtc)
            .Select(row => new BalanceRefundHistoryItem(
                row.Id,
                row.Amount,
                row.Method,
                row.Reason,
                row.PerformedByAccount.Username,
                new DateTimeOffset(row.CreatedAtUtc, TimeSpan.Zero)))
            .ToListAsync(cancellationToken);
    }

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
                THROW 51004, N'Khong the khoa giao dich hoan tien.', 1;
            """, cancellationToken);

    private static BalanceRefundReceipt ToReceipt(BalanceRefund refund) => new(
        refund.Id,
        refund.AccountId,
        refund.Amount,
        refund.BalanceBefore,
        refund.BalanceAfter,
        refund.Method,
        refund.Reason,
        new DateTimeOffset(refund.CreatedAtUtc, TimeSpan.Zero),
        AccountClosed: true);

    private static BillingResult<BalanceRefundReceipt> Failure(
        string code,
        string message) =>
        BillingResult<BalanceRefundReceipt>.Failure(code, message);
}
