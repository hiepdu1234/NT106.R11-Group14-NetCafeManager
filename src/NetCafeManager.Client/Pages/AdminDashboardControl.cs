using System.Text.Json;
using NetCafeManager.Client.Dialogs;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Customers;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Pages;

internal sealed partial class AdminDashboardControl : UserControl
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Func<string, object, CancellationToken, Task<JsonElement>> _send;
    private readonly Action<string, bool> _setStatus;
    private readonly DataGridView _customers = CreateGrid();
    private readonly DataGridView _packages = CreateGrid();
    private readonly DataGridView _inventory = CreateGrid();
    private readonly DataGridView _invoices = CreateGrid();
    private readonly DataGridView _machines = CreateGrid();
    private readonly DataGridView _audit = CreateGrid();
    private readonly List<HourPackageSummary> _packageItems = [];
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f), Multiline = true };
    private readonly Dictionary<TabPage, TabWork> _work = new();
    private readonly AsyncLocal<CancellationToken> _operationToken = new();
    private readonly AsyncLocal<CancellationToken> _loadDeadline = new();
    private CancellationTokenSource? _session;
    private bool _mutationRunning;
#if DEBUG
    private bool _demoInventoryFailureUsed;
#endif

    private sealed class TabWork
    {
        internal required string Title { get; init; }
        internal required TabPage Page { get; init; }
        internal required Func<Task> Load { get; init; }
        internal required Label Status { get; init; }
        internal List<Button> Buttons { get; } = [];
        internal AdminTabLoadState State { get; set; } = AdminTabLoadState.NotLoaded;
        internal bool Running { get; set; }
    }

    internal bool HasActiveSession => _session is not null;

    public AdminDashboardControl(Func<string, object, CancellationToken, Task<JsonElement>> send, Action<string, bool> setStatus)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        Dock = DockStyle.Fill;
        Height = 465;
        MinimumSize = new Size(760, 430);
        BuildLayout();
    }

    public void StartSession()
    {
        Clear();
        _session = new CancellationTokenSource();
#if DEBUG
        _demoInventoryFailureUsed = false;
#endif
        _tabs.SelectedIndex = 0;
        RefreshButtons();
        _ = LoadSelectedTabAsync();
        StartHealthPolling();
    }

    public void Clear()
    {
        var previous = _session;
        _session = null;
        previous?.Cancel();
        previous?.Dispose();
        _mutationRunning = false;
        foreach (var item in _work.Values)
        {
            item.Running = false;
            item.State = AdminTabLoadState.NotLoaded;
            RenderState(item, "Chưa tải dữ liệu");
        }
        foreach (var grid in new[] { _customers, _packages, _inventory, _invoices, _machines, _audit }) grid.Rows.Clear();
        _packageItems.Clear();
        ClearFeatureData();
        ClearHealth();
        ClearUpdates();
        RefreshButtons();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Clear();
            _healthTimer.Dispose();
            _updateTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private void BuildLayout()
    {
        _tabs.TabPages.Add(BuildCustomerTab());
        _tabs.TabPages.Add(BuildPackageTab());
        _tabs.TabPages.Add(BuildInventoryTab());
        _tabs.TabPages.Add(BuildInvoiceTab());
        _tabs.TabPages.Add(BuildMachineTab());
        _tabs.TabPages.Add(BuildProcessMonitoringTab());
        _tabs.TabPages.Add(BuildStatisticsTab());
        _tabs.TabPages.Add(BuildAuditTab());
        _tabs.TabPages.Add(BuildHealthTab());
        _tabs.TabPages.Add(BuildUpdateTab());
        Controls.Add(_tabs);
        Controls.Add(_healthBanner);
        _tabs.SelectedIndexChanged += async (_, _) => await LoadSelectedTabAsync();
        RefreshButtons();
    }

    private Task LoadSelectedTabAsync()
    {
        var page = _tabs.SelectedTab;
        if (_session is null || page is null || !_work.TryGetValue(page, out var item) || item.State != AdminTabLoadState.NotLoaded)
            return Task.CompletedTask;
        return RunAsync(page, item.Load, true);
    }

    private TabPage BuildCustomerTab()
    {
        ConfigureColumns(_customers, ("Id", "Mã tài khoản", 190), ("Username", "Tên đăng nhập", 120),
            ("FullName", "Họ tên", 150), ("Email", "Email", 180), ("Balance", "Số dư", 95), ("IsActive", "Hoạt động", 75));
        return CreateTab("Khách hàng", _customers, ("Làm mới", () => LoadCustomersAsync()),
            ("Tạo tài khoản", CreateCustomerAsync), ("Sửa / khóa", UpdateCustomerAsync), ("Nạp gói giờ", TopUpAsync),
            ("Hoàn tiền & đóng", RefundAsync), ("Lịch sử", ShowCustomerHistoryAsync));
    }

    private TabPage BuildPackageTab()
    {
        ConfigureColumns(_packages, ("Id", "Mã", 60), ("Name", "Tên gói", 220), ("Hours", "Số giờ", 90),
            ("Price", "Giá", 120), ("IsActive", "Đang áp dụng", 100));
        return CreateTab("Gói giờ", _packages, ("Làm mới", () => LoadPackagesAsync()),
            ("Thêm gói", () => SavePackageAsync(null)), ("Sửa gói", () => SavePackageAsync(SelectedPackage())));
    }

    private TabPage BuildInventoryTab()
    {
        ConfigureColumns(_inventory, ("Id", "Mã", 55), ("Name", "Tên dịch vụ", 180), ("Type", "Loại", 100),
            ("Unit", "Đơn vị", 75), ("UnitPrice", "Đơn giá", 100), ("Stock", "Tồn", 70),
            ("Reference", "Mức chuẩn", 85), ("State", "Trạng thái", 90));
        return CreateTab("Kho / sản phẩm", _inventory, ("Làm mới", () => LoadInventoryAsync()),
            ("Thêm", () => SaveInventoryAsync(null)), ("Sửa", () => SaveInventoryAsync(SelectedInventoryItem())),
            ("Nhập / xuất kho", AdjustInventoryAsync), ("Xóa", DeleteInventoryAsync));
    }

    private TabPage BuildInvoiceTab()
    {
        ConfigureColumns(_invoices, ("Id", "Mã HĐ", 70), ("SessionId", "Mã phiên", 80), ("UsageCost", "Tiền giờ", 95),
            ("ServiceCost", "Dịch vụ", 95), ("Total", "Tổng tiền", 105), ("CreatedAt", "Thời điểm", 150), ("Status", "Trạng thái", 115));
        return CreateTab("Hóa đơn", _invoices, ("Làm mới", () => LoadInvoicesAsync()),
            ("Lập từ mã phiên", CreateInvoiceAsync), ("Đã thanh toán", () => SetInvoiceStatusAsync(InvoiceStatuses.Paid)));
    }

    private TabPage BuildMachineTab()
    {
        ConfigureColumns(_machines, ("Id", "Mã", 48), ("Name", "Tên máy", 105), ("DeviceType", "Loại máy", 80), ("IpAddress", "Địa chỉ IP", 105),
            ("Status", "Trạng thái", 105), ("Connection", "Kết nối LAN", 105), ("ActiveUsername", "Khách đang dùng", 130),
            ("EstimatedRemaining", "Còn lại dự kiến", 115), ("BalanceWarningLevel", "Cảnh báo số dư", 120),
            ("LastHeartbeat", "Heartbeat cuối", 138), ("ProgramVersion", "Phiên bản", 72), ("ActiveSession", "Phiên", 62), ("KeyState", "Khóa máy", 95),
            ("CloudSync", "Đồng bộ Cloud", 145), ("Reason", "Lý do", 140));
        return CreateTab("Máy trạm", _machines, ("Làm mới", () => LoadMachinesAsync()),
            ("Cấp mã ghép máy", IssueMachineEnrollmentAsync), ("Thu hồi khóa", RevokeMachineKeyAsync),
            ("Đổi trạng thái", SetMachineStatusAsync), ("Lịch sử trạng thái", ShowMachineHistoryAsync),
            ("Khóa máy", () => QueueRemoteCommandAsync(RemoteCommandTypes.LockComputer)),
            ("Mở khóa", () => QueueRemoteCommandAsync(RemoteCommandTypes.UnlockComputer)),
            ("Đăng xuất máy", () => QueueRemoteCommandAsync(RemoteCommandTypes.LogoutComputer)),
            ("Tắt máy", () => QueueRemoteCommandAsync(RemoteCommandTypes.ShutdownComputer)),
            ("Khởi động lại", () => QueueRemoteCommandAsync(RemoteCommandTypes.RestartComputer)),
            ("Bật máy (WoL)", WakeMachineAsync), ("Thông số Host LAN", ShowHostLanInfoAsync),
            ("Lịch sử lệnh", ShowRemoteCommandHistoryAsync));
    }

    private TabPage BuildAuditTab()
    {
        ConfigureColumns(_audit, ("Id", "Mã", 55), ("Administrator", "Quản trị viên", 110), ("SourceMachine", "Máy nguồn", 95), ("Action", "Hành động", 150),
            ("Target", "Đối tượng", 120), ("Succeeded", "Thành công", 75), ("Description", "Mô tả", 220), ("CreatedAt", "Thời điểm", 145));
        return CreateTab("Nhật ký quản trị", _audit, ("Làm mới", () => LoadAuditAsync()));
    }

    private TabPage CreateTab(string title, Control body, params (string Text, Func<Task> Action)[] actions)
    {
        var page = new TabPage(title) { Padding = new Padding(8) };
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(0, 0, 0, 7) };
        var status = new Label { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 2, 0, 6) };
        var item = new TabWork { Title = title, Page = page, Load = actions[0].Action, Status = status };
        _work.Add(page, item);
        RenderState(item, "Chưa tải dữ liệu");
        for (int i = 0; i < actions.Length; i++)
        {
            var (text, action) = actions[i];
            bool loading = i == 0;
            var button = new Button { Text = text, UseMnemonic = false, AutoSize = true, Height = 34, Margin = new Padding(0, 0, 7, 5) };
            button.Click += async (_, _) => await RunAsync(page, action, loading);
            toolbar.Controls.Add(button);
            item.Buttons.Add(button);
        }
        body.Dock = DockStyle.Fill;
        page.Controls.Add(body);
        page.Controls.Add(status);
        page.Controls.Add(toolbar);
        return page;
    }

    private static void RenderState(TabWork item, string message)
    {
        item.Status.Text = message;
        item.Page.Text = item.Title + (item.State switch
        {
            AdminTabLoadState.NotLoaded => " · Chưa tải",
            AdminTabLoadState.Loading => " · Đang tải",
            AdminTabLoadState.Loaded => " · Đã tải",
            AdminTabLoadState.Failed => " · Lỗi",
            _ => ""
        });
        item.Status.ForeColor = item.State switch
        {
            AdminTabLoadState.Failed => Theme.Error,
            AdminTabLoadState.Loaded => Theme.Success,
            _ => Theme.TextSecondary
        };
    }

    private void RefreshButtons()
    {
        foreach (var item in _work.Values)
            for (int i = 0; i < item.Buttons.Count; i++)
                item.Buttons[i].Enabled = _session is not null && !item.Running &&
                    (i == 0 || (!_mutationRunning && item.State == AdminTabLoadState.Loaded));
    }

    private async Task RunAsync(TabPage page, Func<Task> action, bool loading)
    {
        var session = _session;
        if (session is null || !_work.TryGetValue(page, out var item) || item.Running ||
            (!loading && (_mutationRunning || item.State != AdminTabLoadState.Loaded))) return;
        var token = session.Token;
        var previousToken = _operationToken.Value;
        var previousDeadline = _loadDeadline.Value;
        using var deadline = loading ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
        deadline?.CancelAfter(TimeSpan.FromSeconds(20));
        _operationToken.Value = token;
        _loadDeadline.Value = deadline?.Token ?? token;
        item.Running = true;
        if (loading) item.State = AdminTabLoadState.Loading;
        else _mutationRunning = true;
        RenderState(item, loading ? "Đang tải dữ liệu..." : "Đang thực hiện thao tác...");
        RefreshButtons();
        try
        {
#if DEBUG
            if (loading && item.Title == "Kho / sản phẩm" && !_demoInventoryFailureUsed &&
                Environment.GetEnvironmentVariable("NETCAFE_DEMO_FAIL_ADMIN_TAB") == "inventory")
            {
                _demoInventoryFailureUsed = true;
                throw new InvalidOperationException("Lỗi tải tab mô phỏng (Debug).");
            }
#endif
            await action();
            _loadDeadline.Value.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_session, session)) return;
            if (loading) item.State = AdminTabLoadState.Loaded;
            RenderState(item, loading ? "Đã tải dữ liệu" : "Thao tác đã kết thúc");
        }
        catch (Exception error)
        {
            if (!ReferenceEquals(_session, session) || token.IsCancellationRequested) return;
            if (loading) item.State = AdminTabLoadState.Failed;
            bool uncertain = error is IOException or System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException or JsonException;
            string message = uncertain || string.IsNullOrWhiteSpace(error.Message)
                ? loading
                    ? "Không tải được dữ liệu do mất kết nối, quá thời gian chờ hoặc phản hồi không hợp lệ. Bấm Làm mới để thử lại."
                    : "Thao tác thất bại hoặc chưa rõ kết quả. Làm mới để kiểm tra trước khi thực hiện lại."
                : error.Message;
            RenderState(item, message);
            item.Status.ForeColor = Theme.Error;
            _setStatus(message, true);
        }
        finally
        {
            _operationToken.Value = previousToken;
            _loadDeadline.Value = previousDeadline;
            if (ReferenceEquals(_session, session))
            {
                item.Running = false;
                if (!loading) _mutationRunning = false;
                RefreshButtons();
            }
        }
    }

    private async Task LoadCustomersAsync(CancellationToken cancellationToken = default)
    {
        var items = await SendAsync<List<CustomerSummary>>(NetworkMessageTypes.AdminCustomerList, new { }, cancellationToken);
        SetRows(_customers, items, x => x.Id, x => [x.Id, x.Username, x.FullName ?? "", x.Email, Money(x.Balance), YesNo(x.IsActive)]);
    }

    private async Task LoadPackagesAsync(CancellationToken cancellationToken = default)
    {
        var items = await SendAsync<List<HourPackageSummary>>(NetworkMessageTypes.AdminHourPackageList, new { }, cancellationToken);
        _packageItems.Clear();
        _packageItems.AddRange(items);
        SetRows(_packages, items, x => x.Id, x => [x.Id, x.Name, x.Hours, Money(x.Price), YesNo(x.IsActive)]);
    }

    private async Task LoadInventoryAsync(CancellationToken cancellationToken = default)
    {
        var items = await SendAsync<List<ServiceItemSummary>>(NetworkMessageTypes.AdminInventoryList, new { }, cancellationToken);
        SetRows(_inventory, items, x => x.Id, x => [x.Id, x.Name,
            x.Type == ServiceItemTypes.Product ? "Sản phẩm" : "Ngủ qua đêm", x.Unit ?? "", Money(x.UnitPrice),
            x.StockQuantity?.ToString() ?? "", x.ReferenceStockQuantity?.ToString() ?? "",
            x.InventoryState == InventoryStates.Low ? "Sắp hết" : x.InventoryState == InventoryStates.Normal ? "Bình thường" : "Không áp dụng"]);
    }

    private async Task LoadInvoicesAsync(CancellationToken cancellationToken = default)
    {
        var items = await SendAsync<List<InvoiceSummary>>(NetworkMessageTypes.AdminInvoiceList, new { }, cancellationToken);
        SetRows(_invoices, items, x => x.Id, x => [x.Id, x.UsageSessionId, Money(x.UsageCost), Money(x.ServiceCost),
            Money(x.TotalAmount), LocalTime(x.CreatedAt), x.Status == InvoiceStatuses.Paid ? "Đã thanh toán" : "Chưa thanh toán"]);
    }

    private async Task CreateCustomerAsync()
    {
        using var dialog = new AdminInputDialog("Tạo tài khoản khách hàng");
        var username = dialog.AddText("Tên đăng nhập");
        var email = dialog.AddText("Email");
        var fullName = dialog.AddText("Họ tên");
        var password = dialog.AddText("Mật khẩu", isPassword: true);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        var result = await SendAsync<CustomerResult<CustomerSummary>>(NetworkMessageTypes.AdminCustomerCreate,
            new CreateCustomerRequest(username.Text, email.Text, fullName.Text, password.Text));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadCustomersAsync();
    }

    private async Task UpdateCustomerAsync()
    {
        var selected = SelectedCustomer();
        using var dialog = new AdminInputDialog($"Cập nhật {selected.Username}");
        var email = dialog.AddText("Email", selected.Email);
        var name = dialog.AddText("Họ tên", selected.FullName ?? "");
        var active = dialog.AddCheck("Tài khoản đang hoạt động", selected.IsActive);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        var result = await SendAsync<CustomerResult<CustomerSummary>>(NetworkMessageTypes.AdminCustomerUpdate,
            new UpdateCustomerRequest(selected.Id, email.Text, name.Text, active.Checked));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadCustomersAsync();
    }

    private async Task TopUpAsync()
    {
        var customer = SelectedCustomer();
        if (_packageItems.Count == 0) await LoadPackagesAsync();
        var available = _packageItems.Where(x => x.IsActive).ToArray();
        if (available.Length == 0) throw new InvalidOperationException("Chưa có gói giờ đang áp dụng.");
        using var dialog = new AdminInputDialog($"Nạp tiền cho {customer.Username}");
        var package = dialog.AddCombo("Gói giờ", available, x => $"{x.Name} - {x.Hours} giờ - {Money(x.Price)}");
        var note = dialog.AddText("Ghi chú");
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        var selected = (HourPackageSummary)package.SelectedItem!;
        var result = await SendAsync<BillingResult<TopUpReceipt>>(NetworkMessageTypes.AdminTopUp,
            new TopUpRequest(customer.Id, selected.Id, note.Text, Guid.NewGuid()));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadCustomersAsync();
    }

    private async Task RefundAsync()
    {
        var customer = SelectedCustomer();
        using var dialog = new AdminInputDialog($"Hoàn toàn bộ {Money(customer.Balance)} và đóng {customer.Username}");
        var method = dialog.AddCombo("Phương thức", new[] { RefundMethods.Cash, RefundMethods.BankTransfer },
            x => x == RefundMethods.Cash ? "Tiền mặt" : "Chuyển khoản");
        var reason = dialog.AddText("Lý do");
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        var result = await SendAsync<BillingResult<BalanceRefundReceipt>>(NetworkMessageTypes.AdminRefundCreate,
            new BalanceRefundRequest(customer.Id, (string)method.SelectedItem!, reason.Text, Guid.NewGuid()));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadCustomersAsync();
    }

    private async Task ShowCustomerHistoryAsync()
    {
        var customer = SelectedCustomer();
        var topUps = await SendAsync<List<TopUpHistoryItem>>(NetworkMessageTypes.AdminTopUpHistory, new CustomerIdRequest(customer.Id));
        var refunds = await SendAsync<List<BalanceRefundHistoryItem>>(NetworkMessageTypes.AdminRefundHistory, new CustomerIdRequest(customer.Id));
        using var dialog = new AdminHistoryDialog(customer.Username, topUps, refunds);
        dialog.ShowDialog(FindForm());
    }

    private async Task SavePackageAsync(HourPackageSummary? existing)
    {
        using var dialog = new AdminInputDialog(existing is null ? "Thêm gói giờ" : "Sửa gói giờ");
        var name = dialog.AddText("Tên gói", existing?.Name ?? "");
        var hours = dialog.AddNumber("Số giờ", existing?.Hours ?? 1, 1, 10000, 0);
        var price = dialog.AddNumber("Giá tiền", existing?.Price ?? 10000m, 1, 9_999_999_999m, 0);
        var active = dialog.AddCheck("Đang áp dụng", existing?.IsActive ?? true);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        var result = await SendAsync<BillingResult<HourPackageSummary>>(NetworkMessageTypes.AdminHourPackageSave,
            new SaveHourPackageRequest(existing?.Id, name.Text, (int)hours.Value, price.Value, active.Checked));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadPackagesAsync();
    }

    private async Task SaveInventoryAsync(ServiceItemSummary? existing)
    {
        using var dialog = new AdminInputDialog(existing is null ? "Thêm mặt hàng / dịch vụ" : "Sửa mặt hàng / dịch vụ");
        var name = dialog.AddText("Tên", existing?.Name ?? "");
        var type = dialog.AddCombo("Loại", new[] { ServiceItemTypes.Product, ServiceItemTypes.Overnight },
            x => x == ServiceItemTypes.Product ? "Sản phẩm" : "Ngủ qua đêm");
        type.SelectedItem = existing?.Type ?? ServiceItemTypes.Product;
        var unit = dialog.AddText("Đơn vị", existing?.Unit ?? "");
        var price = dialog.AddNumber("Đơn giá", existing?.UnitPrice ?? 10000m, 0, 9_999_999_999m, 0);
        var stock = dialog.AddNumber("Số lượng tồn", existing?.StockQuantity ?? 0, 0, 1_000_000, 0);
        var reference = dialog.AddNumber("Mức tồn chuẩn", existing?.ReferenceStockQuantity ?? 10, 1, 1_000_000, 0);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        string selectedType = (string)type.SelectedItem!;
        var result = await SendAsync<InventoryResult<ServiceItemSummary>>(NetworkMessageTypes.AdminInventorySave,
            new SaveServiceItemRequest(existing?.Id, name.Text, selectedType, unit.Text, price.Value,
                selectedType == ServiceItemTypes.Product ? (int)stock.Value : null,
                selectedType == ServiceItemTypes.Product ? (int)reference.Value : null));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInventoryAsync();
    }

    private async Task AdjustInventoryAsync()
    {
        var item = SelectedInventoryItem();
        if (item.Type != ServiceItemTypes.Product) throw new InvalidOperationException("Chỉ sản phẩm mới có số lượng tồn kho.");
        using var dialog = new AdminInputDialog($"Nhập / xuất kho: {item.Name}");
        var quantity = dialog.AddNumber("Số lượng thay đổi (âm là xuất kho)", 1, -1_000_000, 1_000_000, 0);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        var result = await SendAsync<InventoryResult<ServiceItemSummary>>(NetworkMessageTypes.AdminInventoryAdjust,
            new AdjustStockRequest(item.Id, (int)quantity.Value));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInventoryAsync();
    }

    private async Task DeleteInventoryAsync()
    {
        var item = SelectedInventoryItem();
        if (MessageBox.Show(FindForm(), $"Xóa '{item.Name}'? Sản phẩm đã phát sinh giao dịch sẽ được Server từ chối xóa.",
            "Xác nhận xóa", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        var result = await SendAsync<InventoryResult<bool>>(NetworkMessageTypes.AdminInventoryDelete, new ServiceItemIdRequest(item.Id));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInventoryAsync();
    }

    private async Task CreateInvoiceAsync()
    {
        using var dialog = new AdminInputDialog("Lập hóa đơn từ phiên đã kết thúc");
        var id = dialog.AddNumber("Mã phiên sử dụng", 1, 1, 9_999_999_999m, 0);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        var result = await SendAsync<InvoiceResult<InvoiceSummary>>(NetworkMessageTypes.AdminInvoiceCreate,
            new CreateInvoiceRequest((long)id.Value, 0m));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInvoicesAsync();
    }

    private async Task SetInvoiceStatusAsync(string status)
    {
        var invoice = SelectedInvoice();
        var result = await SendAsync<InvoiceResult<InvoiceSummary>>(NetworkMessageTypes.AdminInvoiceSetStatus,
            new InvoiceStatusRequest(invoice.Id, status));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInvoicesAsync();
    }

    private async Task LoadMachinesAsync(CancellationToken cancellationToken = default)
    {
        var items = await SendAsync<List<MachineAdminSummary>>(NetworkMessageTypes.AdminMachineList, new { }, cancellationToken);
        SetRows(_machines, items, x => x.Id, x => [x.Id, x.Name, DeviceTypeText(x.DeviceType), x.IpAddress ?? "", MachineStatusText(x.Status),
            ConnectionText(x.ConnectionStatus), x.ActiveUsername ?? "", RemainingText(x.EstimatedRemaining), WarningText(x.BalanceWarningLevel),
            x.LastHeartbeatAt is { } at ? LocalTime(at) : "Chưa có", x.ProgramVersion ?? "—", YesNo(x.HasActiveSession),
            x.IsKeyRevoked ? "Đã thu hồi" : x.HasProvisionedKey ? "Đã cấp (DB)" : "Chưa ghép DB", FormatCloudSyncCell(x), x.MaintenanceReason ?? ""],
            x => x.Status is ComputerStatuses.Maintenance or ComputerStatuses.Incident ? Color.FromArgb(243, 232, 255) :
                x.BalanceWarningLevel is BalanceWarningLevels.Minutes5 or BalanceWarningLevels.Exhausted ? Color.FromArgb(254, 226, 226) :
                x.BalanceWarningLevel == BalanceWarningLevels.Minutes15 ? Color.FromArgb(254, 249, 195) :
                x.Status == ComputerStatuses.InUse ? Color.LightCyan : x.Status == ComputerStatuses.Available ? Color.Honeydew : Color.Gainsboro);
        try
        {
            var cloud = await SendAsync<CloudSyncStatusSummary>(NetworkMessageTypes.AdminCloudSyncStatus, new CloudSyncStatusRequest(), cancellationToken);
            if (!cloud.IsConfigured)
                foreach (DataGridViewRow row in _machines.Rows) row.Cells["CloudSync"].Value = "Tắt (chế độ LAN)";
        }
        catch (OperationCanceledException) { throw; }
        catch { /* Trạng thái Cloud không được cản thao tác LAN. */ }
    }

    private static string FormatCloudSyncCell(MachineAdminSummary item)
    {
        if (item.CloudSyncedAt is not { } at) return item.StatusVersion > 0 ? "Chờ đồng bộ (dữ liệu mới)" : "Chưa đồng bộ";
        bool stale = item.UpdatedAt is { } updated && updated > at.AddSeconds(1);
        return $"{(stale ? "Dữ liệu cũ" : "Đã đồng bộ")} ({at.ToLocalTime():HH:mm:ss dd/MM})";
    }

    private async Task LoadAuditAsync(CancellationToken cancellationToken = default)
    {
        var items = await SendAsync<List<AdministrativeAuditSummary>>(NetworkMessageTypes.AdminAuditList, new { }, cancellationToken);
        SetRows(_audit, items, x => x.Id, x => [x.Id, x.AdministratorUsername, x.SourceMachine ?? "", x.Action, $"{x.TargetType}: {x.TargetId ?? "-"}",
            YesNo(x.Succeeded), x.Description, LocalTime(x.CreatedAt)], x => x.Succeeded ? Color.Honeydew : Color.MistyRose);
    }

    private async Task IssueMachineEnrollmentAsync()
    {
        var current = _machines.CurrentRow?.Tag as MachineAdminSummary;
        using var dialog = new AdminInputDialog("Cấp mã ghép máy một lần");
        var name = dialog.AddText("Tên máy trạm", current?.Name ?? "MAY-01");
        var type = dialog.AddCombo("Loại máy (Server lưu lại, máy trạm không tự đổi được)",
            [MachineDeviceTypes.Client, MachineDeviceTypes.Administration], DeviceTypeText);
        type.SelectedItem = current?.DeviceType ?? MachineDeviceTypes.Client;
        var validity = dialog.AddNumber("Thời hạn hiệu lực (5–120 phút)", 15, 5, 120, 0);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        var result = await SendAsync<AdminResult<MachineEnrollmentIssuedDto>>(NetworkMessageTypes.AdminMachineCreateEnrollment,
            new CreateMachineEnrollmentRequest(name.Text.Trim(), (int)validity.Value, (string?)type.SelectedItem));
        EnsureSuccess(result.IsSuccess, result.Message);
        if (result.Value is { } issued)
        {
            bool copied = false;
            try { Clipboard.SetText(issued.EnrollmentCode); copied = true; } catch { }
            MessageBox.Show(FindForm(), $"Máy trạm: {issued.ComputerName} ({DeviceTypeText(issued.DeviceType)})\nMã ghép một lần: {issued.EnrollmentCode}\nHết hạn: {LocalTime(issued.ExpiresAtUtc)}\n\n" +
                (copied ? "Đã sao chép mã vào Clipboard." : "Không sao chép được mã. Hãy sao chép thủ công."),
                "Đã cấp mã ghép máy", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        _setStatus(result.Message, false);
        await LoadMachinesAsync();
    }

    private async Task RevokeMachineKeyAsync()
    {
        var machine = SelectedMachine();
        using var dialog = new AdminInputDialog($"Thu hồi khóa xác thực - {machine.Name}");
        var reason = dialog.AddText("Lý do thu hồi khóa", "Cấp lại hoặc thu hồi thiết bị");
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        var result = await SendAsync<AdminResult<MachineKeyRevokedDto>>(NetworkMessageTypes.AdminMachineRevokeKey,
            new RevokeMachineKeyRequest(machine.Id, reason.Text));
        EnsureSuccess(result.IsSuccess, result.Message);
        _setStatus(result.Message, false);
        await LoadMachinesAsync();
    }

    private async Task SetMachineStatusAsync()
    {
        var machine = SelectedMachine();
        using var dialog = new AdminInputDialog($"Đổi trạng thái {machine.Name}");
        string[] statuses = [ComputerStatuses.Available, ComputerStatuses.Locked, ComputerStatuses.Maintenance, ComputerStatuses.Incident];
        var status = dialog.AddCombo("Trạng thái", statuses, MachineStatusText);
        status.SelectedItem = statuses.Contains(machine.Status) ? machine.Status : ComputerStatuses.Available;
        var reason = dialog.AddText("Lý do", machine.MaintenanceReason ?? "");
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        var result = await SendAsync<AdminResult<MachineAdminSummary>>(NetworkMessageTypes.AdminMachineSetStatus,
            new SetMachineStatusRequest(machine.Id, (string)status.SelectedItem!, reason.Text));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadMachinesAsync();
    }

    private async Task ShowMachineHistoryAsync()
    {
        var machine = SelectedMachine();
        var history = await SendAsync<List<MachineStatusHistorySummary>>(NetworkMessageTypes.AdminMachineHistoryList, new MachineStatusHistoryRequest(machine.Id));
        string text = string.Join(Environment.NewLine, history.Select(x => $"{LocalTime(x.ChangedAt)} | {MachineStatusText(x.PreviousStatus)} → {MachineStatusText(x.NewStatus)} | {x.AdministratorUsername} | {x.Reason ?? "Không có lý do"}"));
        MessageBox.Show(FindForm(), text.Length == 0 ? "Chưa có lịch sử thay đổi." : text, $"Lịch sử trạng thái - {machine.Name}", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private async Task QueueRemoteCommandAsync(string commandType)
    {
        var machine = SelectedMachine();
        string action = CommandText(commandType);
        if (!ConfirmCommandDialog.Show(FindForm(), $"Gửi lệnh {action.ToLowerInvariant()} cho máy {machine.Name}?")) return;
        var result = await SendAsync<AdminResult<RemoteCommandSummary>>(NetworkMessageTypes.AdminRemoteCommandQueue,
            new QueueRemoteCommandRequest(machine.Id, commandType));
        EnsureSuccess(result.IsSuccess, result.Message);
        _setStatus(result.Message, false);
        await LoadMachinesAsync();
    }

    private async Task ShowRemoteCommandHistoryAsync()
    {
        var machine = SelectedMachine();
        var history = await SendAsync<List<RemoteCommandSummary>>(NetworkMessageTypes.AdminRemoteCommandHistory, new RemoteCommandHistoryRequest(machine.Id));
        string text = string.Join(Environment.NewLine, history.Select(x => $"{LocalTime(x.SentAt)} | {CommandText(x.CommandType)} | {(x.ErrorCode == RemoteCommandPollDefaults.ExpiredErrorCode ? "Hết hạn, máy không nhận hoặc không trả lời" : CommandStatusText(x.Status))} | {x.AdministratorUsername}" +
            (x.ErrorCode is null or RemoteCommandPollDefaults.ExpiredErrorCode ? "" : $" | Lỗi: {x.ErrorCode}")));
        MessageBox.Show(FindForm(), text.Length == 0 ? "Chưa có lệnh điều khiển." : text, $"Lịch sử lệnh - {machine.Name}", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private async Task WakeMachineAsync()
    {
        var machine = SelectedMachine();
        string? mac = null;
        if (string.IsNullOrWhiteSpace(machine.MacAddress))
        {
            using var dialog = new AdminInputDialog($"Bật máy (WoL) - {machine.Name}");
            var input = dialog.AddText("Địa chỉ MAC (AA:BB:CC:DD:EE:FF)");
            if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
            mac = input.Text.Trim();
            if (mac.Length == 0) throw new InvalidOperationException("Hãy nhập địa chỉ MAC của máy trạm.");
        }
        var result = await SendAsync<AdminResult<WakeOnLanResponse>>(NetworkMessageTypes.AdminWakeOnLan, new WakeOnLanRequest(machine.Id, mac));
        EnsureSuccess(result.IsSuccess, result.Message);
        _setStatus(result.Message, false);
        if (result.Value is { } value)
            MessageBox.Show(FindForm(), $"Đã gửi {value.PacketBytesSent} byte đến {value.BroadcastEndpoint}\nMAC: {value.NormalizedMacAddress}\n\nMáy trạm cần bật Wake-on-LAN trong BIOS và card mạng.",
                "Kết quả Wake-on-LAN", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private async Task ShowHostLanInfoAsync()
    {
        var info = await SendAsync<HostLanInfoSummary>(NetworkMessageTypes.AdminHostLanInfo, new { });
        using var dialog = new HostLanInfoDialog(info);
        dialog.ShowDialog(FindForm());
    }

    private async Task<T> SendAsync<T>(string type, object payload, CancellationToken cancellationToken = default) where T : class
    {
        var sessionToken = _operationToken.Value;
        if (!sessionToken.CanBeCanceled || _session is null || sessionToken != _session.Token)
            throw new OperationCanceledException("Phiên quản trị không còn hiệu lực.");
        sessionToken.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, _loadDeadline.Value, cancellationToken);
        var data = await _send(type, payload, linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        if (ResponseMetadata.ReadStatus(data) == false)
            throw new InvalidOperationException(ResponseMetadata.ReadString(data, "message") ?? "Server đã từ chối yêu cầu.");
        return data.Deserialize<T>(JsonOptions) ?? throw new InvalidDataException($"Server không trả dữ liệu {typeof(T).Name} hợp lệ.");
    }

    private CustomerSummary SelectedCustomer() => SelectedItem<CustomerSummary>(_customers, "Hãy chọn khách hàng.");
    private HourPackageSummary SelectedPackage() => SelectedItem<HourPackageSummary>(_packages, "Hãy chọn gói giờ.");
    private ServiceItemSummary SelectedInventoryItem() => SelectedItem<ServiceItemSummary>(_inventory, "Hãy chọn mặt hàng/dịch vụ.");
    private InvoiceSummary SelectedInvoice() => SelectedItem<InvoiceSummary>(_invoices, "Hãy chọn hóa đơn.");
    private MachineAdminSummary SelectedMachine() => SelectedItem<MachineAdminSummary>(_machines, "Hãy chọn máy trạm.");
    private static T SelectedItem<T>(DataGridView grid, string message) where T : class =>
        grid.CurrentRow?.Tag as T ?? throw new InvalidOperationException(message);
    private static void EnsureSuccess(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private static string Money(decimal value) => $"{value:N0} đ";
    private static string YesNo(bool value) => value ? "Có" : "Không";
    private static string LocalTime(DateTimeOffset value) => value.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss");
    private static string RemainingText(TimeSpan? value) => value is { } time ? $"{Math.Max(0, Math.Ceiling(time.TotalMinutes)):N0} phút" : "—";
    private static string WarningText(string value) => value switch
    {
        BalanceWarningLevels.None => "Bình thường", BalanceWarningLevels.Minutes15 => "Còn tối đa 15 phút",
        BalanceWarningLevels.Minutes5 => "Còn tối đa 5 phút", BalanceWarningLevels.Exhausted => "Hết tiền", _ => value
    };
    private static string MachineStatusText(string value) => value switch
    {
        ComputerStatuses.Available => "Trống", ComputerStatuses.InUse => "Đang sử dụng", ComputerStatuses.Locked => "Khóa",
        ComputerStatuses.Maintenance => "Bảo trì", ComputerStatuses.Incident => "Sự cố", ComputerStatuses.Disconnected => "Mất kết nối", _ => value
    };
    private static string ConnectionText(string value) => value switch
    {
        MachineConnectionStatuses.Normal => "Bình thường", MachineConnectionStatuses.AwaitingHeartbeat => "Chờ heartbeat",
        MachineConnectionStatuses.Disconnected => "Mất kết nối", _ => "Chưa xác định"
    };
    private static string CommandText(string value) => value switch
    {
        RemoteCommandTypes.LockComputer => "Khóa máy", RemoteCommandTypes.UnlockComputer => "Mở khóa",
        RemoteCommandTypes.LogoutComputer => "Đăng xuất máy", RemoteCommandTypes.ShutdownComputer => "Tắt máy",
        RemoteCommandTypes.RestartComputer => "Khởi động lại", _ => value
    };
    private static string CommandStatusText(string value) => value switch
    {
        RemoteCommandStatuses.Pending => "Chờ gửi", RemoteCommandStatuses.Sent => "Đã gửi", RemoteCommandStatuses.Acknowledged => "Đã nhận ACK",
        RemoteCommandStatuses.Succeeded => "Thành công", RemoteCommandStatuses.Failed => "Thất bại", _ => value
    };

    private static string DeviceTypeText(string? value) => value switch
    {
        MachineDeviceTypes.Client => "Máy khách",
        MachineDeviceTypes.Administration => "Máy quản trị",
        _ => "Chưa xác định"
    };

    private static DataGridView CreateGrid() => new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false, RowHeadersVisible = false, BackgroundColor = Color.White,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
    };

    private static void ConfigureColumns(DataGridView grid, params (string Name, string Header, int Width)[] columns)
    {
        foreach (var (name, header, width) in columns)
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = name, HeaderText = header, MinimumWidth = Math.Min(width, 80), FillWeight = width });
    }

    // Dòng đang chọn dùng bản đậm hơn của màu nền, để không che mất màu cảnh báo.
    internal static Color SelectedColor(Color back)
    {
        if (back.R == 255 && back.G == 255 && back.B == 255) return Color.FromArgb(191, 219, 254);
        static int Deepen(int channel) => Math.Max(0, 255 - (255 - channel) * 3);
        return Color.FromArgb(Deepen(back.R), Deepen(back.G), Deepen(back.B));
    }

    private static void SetRows<T>(DataGridView grid, IEnumerable<T> items, Func<T, object> key, Func<T, object[]> cells, Func<T, Color>? color = null) where T : class
    {
        object? selectedKey = grid.CurrentRow?.Tag is T selected ? key(selected) : null;
        int column = grid.CurrentCell?.ColumnIndex ?? 0;
        int top = grid.FirstDisplayedScrollingRowIndex;
        object? topKey = top >= 0 && grid.Rows[top].Tag is T firstVisible ? key(firstVisible) : null;
        var sortedColumn = grid.SortedColumn;
        var sortOrder = grid.SortOrder;
        grid.Rows.Clear();
        foreach (var item in items)
        {
            var row = grid.Rows[grid.Rows.Add(cells(item))];
            row.Tag = item;
            Color back = color?.Invoke(item) ?? Color.White;
            row.DefaultCellStyle.BackColor = back;
            row.DefaultCellStyle.SelectionBackColor = SelectedColor(back);
            row.DefaultCellStyle.SelectionForeColor = Color.Black;
        }
        if (sortedColumn is not null && sortOrder != SortOrder.None)
            grid.Sort(sortedColumn, sortOrder == SortOrder.Ascending ? System.ComponentModel.ListSortDirection.Ascending : System.ComponentModel.ListSortDirection.Descending);
        grid.ClearSelection();
        if (grid.Rows.Count == 0) { grid.CurrentCell = null; return; }
        var target = grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => row.Tag is T item && Equals(key(item), selectedKey)) ?? grid.Rows[0];
        grid.CurrentCell = target.Cells[Math.Min(column, grid.Columns.Count - 1)];
        target.Selected = true;
        var visible = grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => row.Tag is T item && Equals(key(item), topKey));
        if (visible is not null && visible.Visible) grid.FirstDisplayedScrollingRowIndex = visible.Index;
    }
}
