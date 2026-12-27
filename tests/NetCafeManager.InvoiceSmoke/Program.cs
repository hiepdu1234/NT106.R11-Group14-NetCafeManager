using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Invoices;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Invoices;

const decimal BalanceAfterSessionCharge = 80_000m;
string connectionString = Environment.GetEnvironmentVariable("NETCAFE_INVOICE_SMOKE_CONNECTION")
    ?? throw new InvalidOperationException("Thiếu NETCAFE_INVOICE_SMOKE_CONNECTION.");
var options = new DbContextOptionsBuilder<NetCafeDbContext>()
    .UseSqlServer(connectionString)
    .Options;
var hasher = new Pbkdf2PasswordHasher();
var adminId = Guid.NewGuid();
var customerId = Guid.NewGuid();
long sessionId;
long laterSessionId;
long runningSessionId;
decimal expectedServiceCost;

await using (var db = new NetCafeDbContext(options))
{
    var hash = hasher.HashPassword("MatKhau!123");
    db.Accounts.AddRange(
        NewAccount(adminId, "admin-invoice", "admin-invoice@example.test", nameof(UserRole.Administrator), hash),
        NewAccount(customerId, "client-invoice", "client-invoice@example.test", nameof(UserRole.Client), hash));
    Account customer = db.Accounts.Local.Single(account => account.Id == customerId);
    customer.Balance = BalanceAfterSessionCharge;
    var computer = new Computer { Name = "MAY-INVOICE", Status = "Trong" };
    db.Computers.Add(computer);
    await db.SaveChangesAsync();

    var session = new UsageSession
    {
        ComputerId = computer.Id,
        AccountId = customerId,
        StartedAtUtc = DateTime.UtcNow.AddHours(-2),
        EndedAtUtc = DateTime.UtcNow,
        HourlyRateApplied = 10_000m,
        UsageCost = 20_000m,
        Status = "KetThuc",
        EndReason = "KhachKetThuc"
    };
    db.UsageSessions.Add(session);
    await db.SaveChangesAsync();

    ServiceItem item = await db.ServiceItems.FirstAsync(row => row.Type == "SanPham");
    db.ServiceUsages.Add(new ServiceUsage
    {
        CommandId = Guid.NewGuid(),
        UsageSessionId = session.Id,
        ServiceItemId = item.Id,
        Quantity = 2,
        UnitPriceApplied = item.UnitPrice,
        StockAfter = item.StockQuantity ?? 0,
        BalanceAfter = customer.Balance,
        PurchasedAtUtc = DateTime.UtcNow
    });
    var later = new UsageSession
    {
        ComputerId = computer.Id,
        AccountId = customerId,
        StartedAtUtc = DateTime.UtcNow.AddMinutes(1),
        EndedAtUtc = DateTime.UtcNow.AddMinutes(5),
        HourlyRateApplied = 10_000m,
        UsageCost = 667m,
        Status = "KetThuc",
        EndReason = "KhachKetThuc"
    };
    var running = new UsageSession
    {
        ComputerId = computer.Id,
        AccountId = customerId,
        StartedAtUtc = DateTime.UtcNow.AddMinutes(6),
        HourlyRateApplied = 10_000m,
        UsageCost = 0m,
        Status = "DangSuDung"
    };
    db.UsageSessions.AddRange(later, running);
    await db.SaveChangesAsync();
    sessionId = session.Id;
    laterSessionId = later.Id;
    runningSessionId = running.Id;
    expectedServiceCost = 2 * item.UnitPrice;
}

var administrator = new AuthenticatedUser(adminId, "admin-invoice", UserRole.Administrator, 0m);
var service = new InvoiceService(connectionString);

IReadOnlyList<UninvoicedSessionSummary> waiting = await service.ListUninvoicedSessionsAsync(administrator);
Assert(waiting.Select(row => row.UsageSessionId).SequenceEqual([laterSessionId, sessionId]),
    "Danh sách chỉ gồm phiên đã kết thúc chưa có hóa đơn, phiên mới nhất đứng đầu.");
Assert(waiting.All(row => row.UsageSessionId != runningSessionId), "Phiên đang chơi không được nằm trong danh sách.");
UninvoicedSessionSummary first = waiting.Single(row => row.UsageSessionId == sessionId);
Assert(first.Username == "client-invoice" && first.ComputerName == "MAY-INVOICE" && first.UsageCost == 20_000m &&
       first.ServiceCost == expectedServiceCost && first.EndedAt > first.StartedAt,
    "Danh sách phải cho biết đúng khách, máy và số tiền của phiên.");
Assert(waiting.Single(row => row.UsageSessionId == laterSessionId).ServiceCost == 0m,
    "Phiên không mua hàng phải có tiền dịch vụ bằng 0.");
Assert((await service.ListUninvoicedSessionsAsync(administrator, maximum: 1)).Single().UsageSessionId == laterSessionId,
    "Giới hạn số dòng phải giữ phiên mới nhất.");
bool listForbidden = false;
try
{
    await service.ListUninvoicedSessionsAsync(new AuthenticatedUser(customerId, "client-invoice", UserRole.Client, 0m));
}
catch (UnauthorizedAccessException)
{
    listForbidden = true;
}
Assert(listForbidden, "Khách hàng không được xem danh sách phiên chưa lập hóa đơn.");

InvoiceResult<InvoiceSummary> unsupportedDiscount = await service.CreateAsync(
    administrator,
    new CreateInvoiceRequest(sessionId, 1_000m));
Assert(!unsupportedDiscount.IsSuccess &&
       unsupportedDiscount.ErrorCode == "INVOICE_DISCOUNT_NOT_SUPPORTED",
    "Không được áp dụng giảm giá ngoài transaction tính tiền.");

InvoiceResult<InvoiceSummary> created = await service.CreateAsync(
    administrator,
    new CreateInvoiceRequest(sessionId, 0m));
if (!created.IsSuccess || created.Value is null)
{
    throw new InvalidOperationException("Phải lập được hóa đơn.");
}

InvoiceSummary createdInvoice = created.Value;
Assert(createdInvoice.TotalAmount == createdInvoice.UsageCost + createdInvoice.ServiceCost,
    "Tổng tiền hóa đơn phải đúng.");
Assert(createdInvoice.TotalAmount == first.UsageCost + first.ServiceCost,
    "Số tiền xem trước phải bằng số tiền trên hóa đơn.");
Assert((await service.ListUninvoicedSessionsAsync(administrator)).Select(row => row.UsageSessionId).SequenceEqual([laterSessionId]),
    "Phiên đã có hóa đơn phải rời khỏi danh sách.");

InvoiceResult<InvoiceSummary> repeated = await service.CreateAsync(
    administrator,
    new CreateInvoiceRequest(sessionId, 0m));
Assert(repeated.IsSuccess && repeated.Value?.Id == createdInvoice.Id,
    "Lập lại phải trả về hóa đơn cũ, không tạo trùng.");

InvoiceResult<InvoiceSummary> paid = await service.SetStatusAsync(
    administrator,
    createdInvoice.Id,
    InvoiceStatuses.Paid);
Assert(paid.IsSuccess && paid.Value?.Status == InvoiceStatuses.Paid,
    "Phải đánh dấu hóa đơn đã thanh toán.");
await using (var verifyDb = new NetCafeDbContext(options))
{
    decimal balanceAfterConfirmation = await verifyDb.Accounts
        .Where(account => account.Id == customerId)
        .Select(account => account.Balance)
        .SingleAsync();
    Assert(balanceAfterConfirmation == BalanceAfterSessionCharge,
        "Xác nhận hóa đơn không được trừ số dư lần thứ hai.");
}

InvoiceResult<InvoiceSummary> duplicatePayment = await service.SetStatusAsync(
    administrator,
    createdInvoice.Id,
    InvoiceStatuses.Paid);
Assert(duplicatePayment.IsSuccess && duplicatePayment.Value?.Id == createdInvoice.Id,
    "Xác nhận lặp lại phải trả về kết quả cũ mà không thay đổi số dư.");

InvoiceResult<InvoiceSummary> debtStatus = await service.SetStatusAsync(
    administrator,
    createdInvoice.Id,
    "CongNo");
Assert(!debtStatus.IsSuccess && debtStatus.ErrorCode == "INVOICE_INVALID_STATUS",
    "Hệ thống trả trước không được chấp nhận trạng thái công nợ.");

Console.WriteLine("Invoice smoke test passed.");

static Account NewAccount(
    Guid id,
    string username,
    string email,
    string role,
    NetCafeManager.Shared.Security.PasswordHash hash) => new()
{
    Id = id,
    Username = username,
    Email = email,
    FullName = username,
    Role = role,
    IsActive = true,
    Balance = 0m,
    PasswordAlgorithm = hash.Algorithm,
    PasswordIterations = hash.Iterations,
    PasswordSaltBase64 = hash.SaltBase64,
    PasswordHashBase64 = hash.HashBase64
};

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

