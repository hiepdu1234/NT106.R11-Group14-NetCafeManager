using System.Data;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Invoices;

public sealed class InvoiceService
{
    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly TimeProvider _timeProvider;
    private const decimal MaxMoney = 9_999_999_999.99m;

    public InvoiceService(string connectionString, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<InvoiceResult<InvoiceSummary>> CreateAsync(
        AuthenticatedUser actor,
        CreateInvoiceRequest request,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => CreateCoreAsync(actor, request, cancellationToken),
            cancellationToken);

    private async Task<InvoiceResult<InvoiceSummary>> CreateCoreAsync(
        AuthenticatedUser actor,
        CreateInvoiceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_FORBIDDEN",
                "Chỉ quản trị viên được lập hóa đơn.");
        }

        if (request.UsageSessionId <= 0 || request.Discount < 0 || request.Discount > MaxMoney)
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_INVALID_INPUT",
                "Mã phiên hoặc số tiền giảm giá không hợp lệ.");
        }

        if (request.Discount != 0m)
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_DISCOUNT_NOT_SUPPORTED",
                "Giảm giá chưa được hỗ trợ cho đến khi được tích hợp vào transaction tính tiền.");
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        // One invoice per session: a second request waits here, then finds the first invoice.
        await SqlConcurrency.LockUsageSessionAsync(db, request.UsageSessionId, cancellationToken);
        Invoice? existing = await db.Invoices
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.UsageSessionId == request.UsageSessionId,
                cancellationToken);
        if (existing is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return InvoiceResult<InvoiceSummary>.Success(
                ToSummary(existing),
                "Phiên sử dụng đã có hóa đơn; hệ thống trả lại hóa đơn hiện có.");
        }

        UsageSession? session = await db.UsageSessions
            .Include(row => row.ServiceUsages)
            .SingleOrDefaultAsync(row => row.Id == request.UsageSessionId, cancellationToken);
        if (session is null)
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_SESSION_NOT_FOUND",
                "Không tìm thấy phiên sử dụng.");
        }

        if (!string.Equals(session.Status, "KetThuc", StringComparison.Ordinal))
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_SESSION_NOT_ENDED",
                "Chỉ lập hóa đơn sau khi phiên sử dụng đã kết thúc.");
        }

        decimal serviceCost;
        decimal subtotal;
        try
        {
            serviceCost = session.ServiceUsages.Sum(
                detail => checked(detail.Quantity * detail.UnitPriceApplied));
            subtotal = checked(session.UsageCost + serviceCost);
        }
        catch (OverflowException)
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_AMOUNT_OVERFLOW",
                "Tổng tiền hóa đơn vượt giới hạn cho phép.");
        }

        if (session.UsageCost < 0m || serviceCost < 0m || subtotal > MaxMoney)
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_INVALID_AMOUNT",
                "Dữ liệu tiền giờ hoặc tiền dịch vụ không hợp lệ.");
        }

        var invoice = new Invoice
        {
            UsageSessionId = session.Id,
            UsageCost = session.UsageCost,
            ServiceCost = serviceCost,
            Discount = 0m,
            TotalAmount = subtotal,
            CreatedAtUtc = _timeProvider.GetUtcNow().UtcDateTime,
            Status = InvoiceStatuses.Unpaid
        };
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return InvoiceResult<InvoiceSummary>.Success(
            ToSummary(invoice),
            "Đã lập hóa đơn cho phiên sử dụng.");
    }

    public async Task<InvoiceResult<InvoiceSummary>> SetStatusAsync(
        AuthenticatedUser actor,
        long invoiceId,
        string status,
        CancellationToken cancellationToken = default)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_FORBIDDEN",
                "Chỉ quản trị viên được xác nhận hóa đơn.");
        }

        if (invoiceId <= 0 || status != InvoiceStatuses.Paid)
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_INVALID_STATUS",
                "Hóa đơn chỉ có thể chuyển sang trạng thái đã thanh toán.");
        }

        await using var db = new NetCafeDbContext(_options);
        Invoice? invoice = await db.Invoices.SingleOrDefaultAsync(
            row => row.Id == invoiceId,
            cancellationToken);

        if (invoice is null)
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_NOT_FOUND",
                "Không tìm thấy hóa đơn.");
        }

        if (invoice.Status == InvoiceStatuses.Paid)
        {
            return InvoiceResult<InvoiceSummary>.Success(
                ToSummary(invoice),
                "Hóa đơn đã được xác nhận thanh toán trước đó.");
        }

        if (invoice.Status != InvoiceStatuses.Unpaid)
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_INVALID_CURRENT_STATUS",
                "Trạng thái hiện tại của hóa đơn không hợp lệ.");
        }

        invoice.Status = InvoiceStatuses.Paid;
        await db.SaveChangesAsync(cancellationToken);

        return InvoiceResult<InvoiceSummary>.Success(
            ToSummary(invoice),
            "Đã xác nhận hóa đơn. Số dư khách hàng không bị trừ lại.");
    }

    public async Task<InvoiceResult<InvoiceSummary>> FindAsync(
        AuthenticatedUser actor,
        long invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return InvoiceResult<InvoiceSummary>.Failure(
                "INVOICE_FORBIDDEN",
                "Chỉ quản trị viên được xem hóa đơn theo mã.");
        }

        await using var db = new NetCafeDbContext(_options);
        Invoice? invoice = await db.Invoices
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == invoiceId, cancellationToken);
        return invoice is null
            ? InvoiceResult<InvoiceSummary>.Failure("INVOICE_NOT_FOUND", "Không tìm thấy hóa đơn.")
            : InvoiceResult<InvoiceSummary>.Success(ToSummary(invoice), "Đã tải hóa đơn.");
    }

    public async Task<IReadOnlyList<InvoiceSummary>> ListAsync(
        AuthenticatedUser actor,
        int maximum = 200,
        CancellationToken cancellationToken = default)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            throw new UnauthorizedAccessException(
                "Chỉ quản trị viên được xem danh sách hóa đơn.");
        }

        int take = Math.Clamp(maximum, 1, 500);
        await using var db = new NetCafeDbContext(_options);
        return await db.Invoices
            .AsNoTracking()
            .OrderByDescending(invoice => invoice.CreatedAtUtc)
            .Take(take)
            .Select(invoice => new InvoiceSummary(
                invoice.Id,
                invoice.UsageSessionId,
                invoice.UsageCost,
                invoice.ServiceCost,
                invoice.Discount,
                invoice.TotalAmount,
                new DateTimeOffset(invoice.CreatedAtUtc, TimeSpan.Zero),
                invoice.Status))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Các phiên đã kết thúc mà chưa có hóa đơn, phiên mới nhất đứng đầu.</summary>
    public async Task<IReadOnlyList<UninvoicedSessionSummary>> ListUninvoicedSessionsAsync(
        AuthenticatedUser actor,
        int maximum = 200,
        CancellationToken cancellationToken = default)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            throw new UnauthorizedAccessException(
                "Chỉ quản trị viên được xem các phiên chưa lập hóa đơn.");
        }

        int take = Math.Clamp(maximum, 1, 500);
        await using var db = new NetCafeDbContext(_options);
        return await db.UsageSessions
            .AsNoTracking()
            .Where(session => session.Status == UsageSessionStatuses.Ended && session.Invoice == null)
            .OrderByDescending(session => session.EndedAtUtc)
            .ThenByDescending(session => session.Id)
            .Take(take)
            .Select(session => new UninvoicedSessionSummary(
                session.Id,
                session.Account.Username,
                session.Account.FullName,
                session.Computer.Name,
                new DateTimeOffset(session.StartedAtUtc, TimeSpan.Zero),
                new DateTimeOffset(session.EndedAtUtc ?? session.StartedAtUtc, TimeSpan.Zero),
                session.UsageCost,
                session.ServiceUsages.Sum(detail => detail.Quantity * detail.UnitPriceApplied)))
            .ToListAsync(cancellationToken);
    }

    private static InvoiceSummary ToSummary(Invoice invoice) =>
        new(
            invoice.Id,
            invoice.UsageSessionId,
            invoice.UsageCost,
            invoice.ServiceCost,
            invoice.Discount,
            invoice.TotalAmount,
            new DateTimeOffset(invoice.CreatedAtUtc, TimeSpan.Zero),
            invoice.Status);
}
