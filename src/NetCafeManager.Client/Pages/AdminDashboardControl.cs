using System.Text.Json;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Customers;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

using NetCafeManager.Client.Dialogs;

namespace NetCafeManager.Client.Pages;

internal sealed partial class AdminDashboardControl : UserControl
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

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
        internal List<Button> Buttons { get; } = new();
        internal AdminTabLoadState State { get; set; } = AdminTabLoadState.NotLoaded;
        internal bool Running { get; set; }
    }

    internal bool HasActiveSession => _session is not null;

    public AdminDashboardControl(
        Func<string, object, CancellationToken, Task<JsonElement>> send,
        Action<string, bool> setStatus)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        Dock = DockStyle.Fill;
        Height = 465;
        MinimumSize = new Size(760, 430);
        BuildLayout();
    }

    // Start only after the Server-authenticated Admin page is visible.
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
        foreach (TabWork item in _work.Values)
        {
            item.Running = false;
            item.State = AdminTabLoadState.NotLoaded;
            RenderState(item, "Chưa tải dữ liệu");
        }
        _customers.Rows.Clear();
        _packages.Rows.Clear();
        _inventory.Rows.Clear();
        _invoices.Rows.Clear();
        _machines.Rows.Clear();
        _audit.Rows.Clear();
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
        if (_session is null || page is null || !_work.TryGetValue(page, out var item) ||
            item.State != AdminTabLoadState.NotLoaded)
            return Task.CompletedTask;
        return RunAsync(page, item.Load, loading: true);
    }

    private TabPage BuildCustomerTab()
    {
        ConfigureColumns(_customers,
            ("Id", "Mã tài khoản", 190),
            ("Username", "Tên đăng nhập", 120),
            ("FullName", "Họ tên", 150),
            ("Email", "Email", 180),
            ("Balance", "Số dư", 95),
            ("IsActive", "Hoạt động", 75));

        return CreateTab(
            "Khách hàng",
            _customers,
            ("Làm mới", () => LoadCustomersAsync()),
            ("Tạo tài khoản", CreateCustomerAsync),
            ("Sửa / khóa", UpdateCustomerAsync),
            ("Nạp gói giờ", TopUpAsync),
            ("Hoàn tiền & đóng", RefundAsync),
            ("Lịch sử", ShowCustomerHistoryAsync));
    }

    private TabPage BuildPackageTab()
    {
        ConfigureColumns(_packages,
            ("Id", "Mã", 60),
            ("Name", "Tên gói", 220),
            ("Hours", "Số giờ", 90),
            ("Price", "Giá", 120),
            ("IsActive", "Đang áp dụng", 100));

        return CreateTab(
            "Gói giờ",
            _packages,
            ("Làm mới", () => LoadPackagesAsync()),
            ("Thêm gói", () => SavePackageAsync(null)),
            ("Sửa gói", () => SavePackageAsync(SelectedPackage())));
    }

    private TabPage BuildInventoryTab()
    {
        ConfigureColumns(_inventory,
            ("Id", "Mã", 55),
            ("Name", "Tên dịch vụ", 180),
            ("Type", "Loại", 100),
            ("Unit", "Đơn vị", 75),
            ("UnitPrice", "Đơn giá", 100),
            ("Stock", "Tồn", 70),
            ("Reference", "Mức chuẩn", 85),
            ("State", "Trạng thái", 90));

        return CreateTab(
            "Kho / sản phẩm",
            _inventory,
            ("Làm mới", () => LoadInventoryAsync()),
            ("Thêm", () => SaveInventoryAsync(null)),
            ("Sửa", () => SaveInventoryAsync(SelectedInventoryItem())),
            ("Nhập / xuất kho", AdjustInventoryAsync),
            ("Xóa", DeleteInventoryAsync));
    }

    private TabPage BuildInvoiceTab()
    {
        ConfigureColumns(_invoices,
            ("Id", "Mã HĐ", 70),
            ("SessionId", "Mã phiên", 80),
            ("UsageCost", "Tiền giờ", 95),
            ("ServiceCost", "Dịch vụ", 95),
            ("Total", "Tổng tiền", 105),
            ("CreatedAt", "Thời điểm", 150),
            ("Status", "Trạng thái", 115));

        return CreateTab(
            "Hóa đơn",
            _invoices,
            ("Làm mới", () => LoadInvoicesAsync()),
            ("Lập từ mã phiên", CreateInvoiceAsync),
            ("Đã thanh toán", () => SetInvoiceStatusAsync(InvoiceStatuses.Paid)),
            ("Chưa thanh toán", () => SetInvoiceStatusAsync(InvoiceStatuses.Unpaid)));
    }

    private TabPage BuildMachineTab()
    {
        ConfigureColumns(_machines,
            ("Id", "Mã máy", 60),
            ("Name", "Tên máy", 120),
            ("DeviceType", "Loại máy", 80),
            ("IpAddress", "Địa chỉ IP", 120),
            ("Status", "Trạng thái", 100),
            ("Connection", "Kết nối LAN", 105),
            ("ActiveUsername", "Khách đang dùng", 130),
            ("EstimatedRemaining", "Còn lại dự kiến", 115),
            ("BalanceWarningLevel", "Cảnh báo số dư", 120),
            ("LastHeartbeat", "Heartbeat cuối", 150),
            ("ProgramVersion", "Phiên bản", 72),
            ("ActiveSession", "Đang có phiên", 90),
            ("KeyState", "Khóa máy", 95),
            ("CloudSync", "Đồng bộ Cloud", 145),
            ("Reason", "Lý do", 180));

        return CreateTab(
            "Máy trạm",
            _machines,
            ("Làm mới", () => LoadMachinesAsync()),
            ("Cấp mã ghép máy", IssueMachineEnrollmentAsync),
            ("Thu hồi khóa", RevokeMachineKeyAsync),
            ("Đổi trạng thái", SetMachineStatusAsync),
            ("Lịch sử trạng thái", ShowMachineHistoryAsync),
            ("Khóa máy", () => QueueRemoteCommandAsync(RemoteCommandTypes.LockComputer)),
            ("Mở khóa", () => QueueRemoteCommandAsync(RemoteCommandTypes.UnlockComputer)),
            ("Đăng xuất máy", () => QueueRemoteCommandAsync(RemoteCommandTypes.LogoutComputer)),
            ("Tắt máy", () => QueueRemoteCommandAsync(RemoteCommandTypes.ShutdownComputer)),
            ("Khởi động lại", () => QueueRemoteCommandAsync(RemoteCommandTypes.RestartComputer)),
            ("Bật máy (WoL)", WakeMachineAsync),
            ("Thông số Host LAN", ShowHostLanInfoAsync),
            ("Lịch sử lệnh", ShowRemoteCommandHistoryAsync));
    }

    private TabPage BuildAuditTab()
    {
        ConfigureColumns(_audit,
            ("Id", "Mã", 55),
            ("Administrator", "Quản trị viên", 110),
            ("SourceMachine", "Máy nguồn", 95),
            ("Action", "Hành động", 150),
            ("Target", "Đối tượng", 120),
            ("Succeeded", "Thành công", 75),
            ("Description", "Mô tả", 220),
            ("CreatedAt", "Thời điểm", 145));

        return CreateTab(
            "Nhật ký quản trị",
            _audit,
            ("Làm mới", () => LoadAuditAsync()));
    }

    private TabPage CreateTab(
        string title,
        Control body,
        params (string Text, Func<Task> Action)[] actions)
    {
        var page = new TabPage(title) { Padding = new Padding(8) };
        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            Padding = new Padding(0, 0, 0, 7)
        };
        // The first action on each existing tab is its refresh/read operation.
        var status = new Label { Dock = DockStyle.Top, AutoSize = true, Text = "Chưa tải dữ liệu", Padding = new Padding(0, 2, 0, 6) };
        var item = new TabWork { Title = title, Page = page, Load = actions[0].Action, Status = status };
        _work.Add(page, item);
        RenderState(item, "Chưa tải dữ liệu");
        for (int i = 0; i < actions.Length; i++)
        {
            var (text, action) = actions[i];
            bool loading = i == 0;
            var button = new Button
            {
                Text = text,
                UseMnemonic = false,
                AutoSize = true,
                Height = 34,
                Margin = new Padding(0, 0, 7, 5)
            };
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
        foreach (TabWork item in _work.Values)
        {
            for (int i = 0; i < item.Buttons.Count; i++)
                item.Buttons[i].Enabled = _session is not null && !item.Running &&
                    (i == 0 || (!_mutationRunning && item.State == AdminTabLoadState.Loaded));
        }
    }

    private async Task RunAsync(TabPage page, Func<Task> action, bool loading)
    {
        var session = _session;
        if (session is null || !_work.TryGetValue(page, out var item) || item.Running ||
            (!loading && (_mutationRunning || item.State != AdminTabLoadState.Loaded))) return;
        CancellationToken token = session.Token;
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
            // Opt-in one-shot local failure for regression tests. No request is sent.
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
            RenderState(item, RefusalText(error) ?? (loading ? (deadline?.IsCancellationRequested == true
                ? "Quá thời gian tải tab. Bấm Làm mới để thử lại."
                : "Tải thất bại. Bấm Làm mới để thử lại.") :
                "Thao tác thất bại hoặc chưa rõ kết quả. Làm mới để kiểm tra trước khi thực hiện lại."));
            item.Status.ForeColor = Theme.Error;
            _setStatus(item.Status.Text, true);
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
        List<CustomerSummary> items = await SendAsync<List<CustomerSummary>>(
            NetworkMessageTypes.AdminCustomerList,
            new { },
            cancellationToken);
        GridPosition position = RememberPosition(_customers);
        _customers.Rows.Clear();
        foreach (CustomerSummary item in items)
        {
            _customers.Rows.Add(
                item.Id,
                item.Username,
                item.FullName ?? string.Empty,
                item.Email,
                $"{item.Balance:N0} đ",
                item.IsActive ? "Có" : "Không");
            _customers.Rows[^1].Tag = item;
        }
        SelectFirst(_customers);
        RestorePosition(_customers, position);
    }

    private async Task LoadPackagesAsync(CancellationToken cancellationToken = default)
    {
        List<HourPackageSummary> items = await SendAsync<List<HourPackageSummary>>(
            NetworkMessageTypes.AdminHourPackageList,
            new { },
            cancellationToken);
        _packageItems.Clear();
        _packageItems.AddRange(items);
        GridPosition position = RememberPosition(_packages);
        _packages.Rows.Clear();
        foreach (HourPackageSummary item in items)
        {
            _packages.Rows.Add(
                item.Id,
                item.Name,
                item.Hours,
                $"{item.Price:N0} đ",
                item.IsActive ? "Có" : "Không");
        }
        SelectFirst(_packages);
        RestorePosition(_packages, position);
    }

    private async Task LoadInventoryAsync(CancellationToken cancellationToken = default)
    {
        List<ServiceItemSummary> items = await SendAsync<List<ServiceItemSummary>>(
            NetworkMessageTypes.AdminInventoryList,
            new { },
            cancellationToken);
        GridPosition position = RememberPosition(_inventory);
        _inventory.Rows.Clear();
        foreach (ServiceItemSummary item in items)
        {
            _inventory.Rows.Add(
                item.Id,
                item.Name,
                ItemTypeText(item.Type),
                item.Unit ?? string.Empty,
                $"{item.UnitPrice:N0} đ",
                item.StockQuantity!,
                item.ReferenceStockQuantity!,
                InventoryStateText(item.InventoryState));
            _inventory.Rows[^1].Tag = item;
        }
        SelectFirst(_inventory);
        RestorePosition(_inventory, position);
    }

    private async Task LoadInvoicesAsync(CancellationToken cancellationToken = default)
    {
        List<InvoiceSummary> items = await SendAsync<List<InvoiceSummary>>(
            NetworkMessageTypes.AdminInvoiceList,
            new { },
            cancellationToken);
        GridPosition position = RememberPosition(_invoices);
        _invoices.Rows.Clear();
        foreach (InvoiceSummary item in items)
        {
            _invoices.Rows.Add(
                item.Id,
                item.UsageSessionId,
                $"{item.UsageCost:N0} đ",
                $"{item.ServiceCost:N0} đ",
                $"{item.TotalAmount:N0} đ",
                item.CreatedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
                InvoiceStatusText(item.Status));
            _invoices.Rows[^1].Tag = item;
        }
        SelectFirst(_invoices);
        RestorePosition(_invoices, position);
    }

    private async Task CreateCustomerAsync()
    {
        using var dialog = new AdminInputDialog("Tạo tài khoản khách hàng");
        TextBox username = dialog.AddText("Tên đăng nhập");
        TextBox email = dialog.AddText("Email");
        TextBox fullName = dialog.AddText("Họ tên");
        TextBox password = dialog.AddText("Mật khẩu", isPassword: true);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;

        CustomerResult<CustomerSummary> result =
            await SendAsync<CustomerResult<CustomerSummary>>(
                NetworkMessageTypes.AdminCustomerCreate,
                new CreateCustomerRequest(
                    username.Text,
                    email.Text,
                    fullName.Text,
                    password.Text));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadCustomersAsync();
    }

    private async Task UpdateCustomerAsync()
    {
        CustomerSummary selected = SelectedCustomer();
        using var dialog = new AdminInputDialog($"Cập nhật {selected.Username}");
        TextBox email = dialog.AddText("Email", selected.Email);
        TextBox fullName = dialog.AddText("Họ tên", selected.FullName ?? string.Empty);
        CheckBox active = dialog.AddCheck("Tài khoản đang hoạt động", selected.IsActive);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;

        CustomerResult<CustomerSummary> result =
            await SendAsync<CustomerResult<CustomerSummary>>(
                NetworkMessageTypes.AdminCustomerUpdate,
                new UpdateCustomerRequest(
                    selected.Id,
                    email.Text,
                    fullName.Text,
                    active.Checked));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadCustomersAsync();
    }

    private async Task TopUpAsync()
    {
        CustomerSummary customer = SelectedCustomer();
        if (_packageItems.Count == 0)
        {
            await LoadPackagesAsync();
        }

        HourPackageSummary[] available = _packageItems
            .Where(item => item.IsActive)
            .ToArray();
        if (available.Length == 0)
        {
            throw new InvalidOperationException("Chưa có gói giờ đang áp dụng.");
        }

        using var dialog = new AdminInputDialog($"Nạp tiền cho {customer.Username}");
        ComboBox package = dialog.AddCombo(
            "Gói giờ",
            available,
            item => $"{item.Name} - {item.Hours} giờ - {item.Price:N0} đ");
        TextBox note = dialog.AddText("Ghi chú");
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;

        HourPackageSummary selected = (HourPackageSummary)package.SelectedItem!;
        BillingResult<TopUpReceipt> result =
            await SendAsync<BillingResult<TopUpReceipt>>(
                NetworkMessageTypes.AdminTopUp,
                new TopUpRequest(
                    customer.Id,
                    selected.Id,
                    note.Text,
                    Guid.NewGuid()));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadCustomersAsync();
    }

    private async Task RefundAsync()
    {
        CustomerSummary customer = SelectedCustomer();
        using var dialog = new AdminInputDialog(
            $"Hoàn toàn bộ {customer.Balance:N0} đ và đóng {customer.Username}");
        ComboBox method = dialog.AddCombo(
            "Phương thức",
            new[] { RefundMethods.Cash, RefundMethods.BankTransfer },
            value => value == RefundMethods.Cash ? "Tiền mặt" : "Chuyển khoản");
        TextBox reason = dialog.AddText("Lý do");
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;

        BillingResult<BalanceRefundReceipt> result =
            await SendAsync<BillingResult<BalanceRefundReceipt>>(
                NetworkMessageTypes.AdminRefundCreate,
                new BalanceRefundRequest(
                    customer.Id,
                    (string)method.SelectedItem!,
                    reason.Text,
                    Guid.NewGuid()));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadCustomersAsync();
    }

    private async Task ShowCustomerHistoryAsync()
    {
        CustomerSummary customer = SelectedCustomer();
        List<TopUpHistoryItem> topUps = await SendAsync<List<TopUpHistoryItem>>(
            NetworkMessageTypes.AdminTopUpHistory,
            new CustomerIdRequest(customer.Id));
        List<BalanceRefundHistoryItem> refunds =
            await SendAsync<List<BalanceRefundHistoryItem>>(
                NetworkMessageTypes.AdminRefundHistory,
                new CustomerIdRequest(customer.Id));
        using var history = new AdminHistoryDialog(customer.Username, topUps, refunds);
        history.ShowDialog(FindForm());
    }

    private async Task SavePackageAsync(HourPackageSummary? existing)
    {
        using var dialog = new AdminInputDialog(
            existing is null ? "Thêm gói giờ" : "Sửa gói giờ");
        TextBox name = dialog.AddText("Tên gói", existing?.Name ?? string.Empty);
        NumericUpDown hours = dialog.AddNumber("Số giờ", existing?.Hours ?? 1, 1, 10000, 0);
        NumericUpDown price = dialog.AddNumber("Giá tiền", existing?.Price ?? 10000m, 1, 9_999_999_999m, 0);
        CheckBox active = dialog.AddCheck("Đang áp dụng", existing?.IsActive ?? true);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;

        BillingResult<HourPackageSummary> result =
            await SendAsync<BillingResult<HourPackageSummary>>(
                NetworkMessageTypes.AdminHourPackageSave,
                new SaveHourPackageRequest(
                    existing?.Id,
                    name.Text,
                    (int)hours.Value,
                    price.Value,
                    active.Checked));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadPackagesAsync();
    }

    private async Task SaveInventoryAsync(ServiceItemSummary? existing)
    {
        using var dialog = new AdminInputDialog(
            existing is null ? "Thêm mặt hàng / dịch vụ" : "Sửa mặt hàng / dịch vụ");
        TextBox name = dialog.AddText("Tên", existing?.Name ?? string.Empty);
        ComboBox type = dialog.AddCombo(
            "Loại",
            new[] { ServiceItemTypes.Product, ServiceItemTypes.Overnight },
            value => value == ServiceItemTypes.Product ? "Sản phẩm" : "Ngủ qua đêm");
        type.SelectedItem = existing?.Type ?? ServiceItemTypes.Product;
        TextBox unit = dialog.AddText("Đơn vị", existing?.Unit ?? string.Empty);
        NumericUpDown price = dialog.AddNumber(
            "Đơn giá", existing?.UnitPrice ?? 10000m, 0, 9_999_999_999m, 0);
        NumericUpDown stock = dialog.AddNumber(
            "Số lượng tồn", existing?.StockQuantity ?? 0, 0, 1_000_000, 0);
        NumericUpDown reference = dialog.AddNumber(
            "Mức tồn chuẩn", existing?.ReferenceStockQuantity ?? 10, 1, 1_000_000, 0);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;

        string selectedType = (string)type.SelectedItem!;
        InventoryResult<ServiceItemSummary> result =
            await SendAsync<InventoryResult<ServiceItemSummary>>(
                NetworkMessageTypes.AdminInventorySave,
                new SaveServiceItemRequest(
                    existing?.Id,
                    name.Text,
                    selectedType,
                    unit.Text,
                    price.Value,
                    selectedType == ServiceItemTypes.Product ? (int)stock.Value : null,
                    selectedType == ServiceItemTypes.Product ? (int)reference.Value : null));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInventoryAsync();
    }

    private async Task AdjustInventoryAsync()
    {
        ServiceItemSummary item = SelectedInventoryItem();
        if (item.Type != ServiceItemTypes.Product)
        {
            throw new InvalidOperationException("Chỉ sản phẩm mới có số lượng tồn kho.");
        }

        using var dialog = new AdminInputDialog($"Nhập / xuất kho: {item.Name}");
        NumericUpDown quantity = dialog.AddNumber(
            "Số lượng thay đổi (âm là xuất kho)", 1, -1_000_000, 1_000_000, 0);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;

        InventoryResult<ServiceItemSummary> result =
            await SendAsync<InventoryResult<ServiceItemSummary>>(
                NetworkMessageTypes.AdminInventoryAdjust,
                new AdjustStockRequest(item.Id, (int)quantity.Value));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInventoryAsync();
    }

    private async Task DeleteInventoryAsync()
    {
        ServiceItemSummary item = SelectedInventoryItem();
        DialogResult answer = MessageBox.Show(
            FindForm(),
            $"Xóa '{item.Name}'? Sản phẩm đã phát sinh giao dịch sẽ được Server từ chối xóa.",
            "Xác nhận xóa",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;

        InventoryResult<bool> result = await SendAsync<InventoryResult<bool>>(
            NetworkMessageTypes.AdminInventoryDelete,
            new ServiceItemIdRequest(item.Id));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInventoryAsync();
    }

    private async Task CreateInvoiceAsync()
    {
        using var dialog = new AdminInputDialog("Lập hóa đơn từ phiên đã kết thúc");
        NumericUpDown sessionId = dialog.AddNumber(
            "Mã phiên sử dụng", 1, 1, 9_999_999_999m, 0);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;

        InvoiceResult<InvoiceSummary> result =
            await SendAsync<InvoiceResult<InvoiceSummary>>(
                NetworkMessageTypes.AdminInvoiceCreate,
                new CreateInvoiceRequest((long)sessionId.Value, 0m));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInvoicesAsync();
    }

    private async Task SetInvoiceStatusAsync(string status)
    {
        InvoiceSummary invoice = SelectedInvoice();
        InvoiceResult<InvoiceSummary> result =
            await SendAsync<InvoiceResult<InvoiceSummary>>(
                NetworkMessageTypes.AdminInvoiceSetStatus,
                new InvoiceStatusRequest(invoice.Id, status));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInvoicesAsync();
    }

    private async Task LoadMachinesAsync(
        CancellationToken cancellationToken = default)
    {
        List<MachineAdminSummary> items =
            await SendAsync<List<MachineAdminSummary>>(
                NetworkMessageTypes.AdminMachineList,
                new { },
                cancellationToken);
        GridPosition position = RememberPosition(_machines);
        _machines.Rows.Clear();
        foreach (MachineAdminSummary item in items)
        {
            int index = _machines.Rows.Add(
                item.Id,
                item.Name,
                DeviceTypeText(item.DeviceType),
                item.IpAddress ?? string.Empty,
                MachineStatusText(item.Status),
                ConnectionText(item.ConnectionStatus),
                item.ActiveUsername ?? string.Empty,
                RemainingText(item.EstimatedRemaining),
                WarningText(item.BalanceWarningLevel),
                item.LastHeartbeatAt?.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss")
                    ?? "Chưa có",
                item.ProgramVersion ?? "—",
                item.HasActiveSession ? "Có" : "Không",
                KeyStateText(item),
                CloudSyncText(item),
                item.MaintenanceReason ?? string.Empty);
            DataGridViewRow row = _machines.Rows[index];
            row.Tag = item;
            row.DefaultCellStyle.BackColor = item.Status switch
            {
                ComputerStatuses.Available => Color.Honeydew,
                ComputerStatuses.InUse => BalanceWarningColor(item.BalanceWarningLevel) ?? Color.LightCyan,
                ComputerStatuses.Maintenance => Color.LemonChiffon,
                ComputerStatuses.Incident => Color.MistyRose,
                ComputerStatuses.Disconnected => Color.Gainsboro,
                ComputerStatuses.Locked => Color.LightGray,
                _ => Color.White
            };
        }
        SelectFirst(_machines);
        RestorePosition(_machines, position);
        await ShowCloudSyncStateAsync(cancellationToken);
    }

    private async Task LoadAuditAsync(
        CancellationToken cancellationToken = default)
    {
        List<AdministrativeAuditSummary> items =
            await SendAsync<List<AdministrativeAuditSummary>>(
                NetworkMessageTypes.AdminAuditList,
                new { },
                cancellationToken);
        GridPosition position = RememberPosition(_audit);
        _audit.Rows.Clear();
        foreach (AdministrativeAuditSummary item in items)
        {
            int index = _audit.Rows.Add(
                item.Id,
                item.AdministratorUsername,
                item.SourceMachine ?? string.Empty,
                item.Action,
                $"{item.TargetType}: {item.TargetId ?? "-"}",
                item.Succeeded ? "Có" : "Không",
                item.Description,
                item.CreatedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"));
            _audit.Rows[index].Tag = item;
            _audit.Rows[index].DefaultCellStyle.BackColor =
                item.Succeeded ? Color.Honeydew : Color.MistyRose;
        }
        SelectFirst(_audit);
        RestorePosition(_audit, position);
    }

    private async Task SetMachineStatusAsync()
    {
        MachineAdminSummary machine = SelectedMachine();
        using var dialog = new AdminInputDialog($"Đổi trạng thái {machine.Name}");
        string[] statuses =
        [
            ComputerStatuses.Available,
            ComputerStatuses.Locked,
            ComputerStatuses.Maintenance,
            ComputerStatuses.Incident
        ];
        ComboBox status = dialog.AddCombo(
            "Trạng thái",
            statuses,
            MachineStatusText);
        status.SelectedItem = statuses.Contains(machine.Status)
            ? machine.Status
            : ComputerStatuses.Available;
        TextBox reason = dialog.AddText(
            "Lý do",
            machine.MaintenanceReason ?? string.Empty);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
        {
            return;
        }

        AdminResult<MachineAdminSummary> result =
            await SendAsync<AdminResult<MachineAdminSummary>>(
                NetworkMessageTypes.AdminMachineSetStatus,
                new SetMachineStatusRequest(
                    machine.Id,
                    status.SelectedItem?.ToString(),
                    reason.Text));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadMachinesAsync();
    }

    private async Task ShowMachineHistoryAsync()
    {
        MachineAdminSummary machine = SelectedMachine();
        List<MachineStatusHistorySummary> history =
            await SendAsync<List<MachineStatusHistorySummary>>(
                NetworkMessageTypes.AdminMachineHistoryList,
                new MachineStatusHistoryRequest(machine.Id));
        string text = string.Join(
            Environment.NewLine,
            history.Select(item =>
                $"{item.ChangedAt.ToLocalTime():dd/MM/yyyy HH:mm} | " +
                $"{MachineStatusText(item.PreviousStatus)} -> {MachineStatusText(item.NewStatus)} | " +
                $"{item.AdministratorUsername} | {item.Reason ?? "Không có lý do"}"));
        MessageBox.Show(
            FindForm(),
            text.Length == 0 ? "Chưa có lịch sử thay đổi." : text,
            $"Lịch sử trạng thái - {machine.Name}",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private async Task QueueRemoteCommandAsync(string commandType)
    {
        MachineAdminSummary machine = SelectedMachine();
        string action = commandType switch
        {
            RemoteCommandTypes.LockComputer => "khóa",
            RemoteCommandTypes.UnlockComputer => "mở khóa",
            RemoteCommandTypes.ShutdownComputer => "tắt",
            RemoteCommandTypes.RestartComputer => "khởi động lại",
            _ => "đăng xuất tài khoản trên"
        };
        if (!ConfirmCommandDialog.Show(FindForm(), $"Gửi lệnh {action} máy {machine.Name}?"))
        {
            return;
        }

        AdminResult<RemoteCommandSummary> result =
            await SendAsync<AdminResult<RemoteCommandSummary>>(
                NetworkMessageTypes.AdminRemoteCommandQueue,
                new QueueRemoteCommandRequest(machine.Id, commandType));
        EnsureSuccess(result.IsSuccess, result.Message);
        _setStatus(result.Message, false);
        await LoadMachinesAsync();
        await LoadAuditAsync();
    }

    private async Task ShowRemoteCommandHistoryAsync()
    {
        MachineAdminSummary machine = SelectedMachine();
        List<RemoteCommandSummary> history =
            await SendAsync<List<RemoteCommandSummary>>(
                NetworkMessageTypes.AdminRemoteCommandHistory,
                new RemoteCommandHistoryRequest(machine.Id));
        string text = string.Join(
            Environment.NewLine,
            history.Select(item =>
                $"{item.SentAt.ToLocalTime():dd/MM/yyyy HH:mm} | " +
                $"{CommandText(item.CommandType)} | {CommandResultText(item)} | " +
                $"{item.AdministratorUsername}" +
                (item.ErrorCode is null or RemoteCommandPollDefaults.ExpiredErrorCode ? string.Empty : $" | Lỗi: {item.ErrorCode}")));
        MessageBox.Show(
            FindForm(),
            text.Length == 0 ? "Chưa có lệnh điều khiển." : text,
            $"Lịch sử lệnh - {machine.Name}",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private async Task<T> SendAsync<T>(
        string type,
        object payload,
        CancellationToken cancellationToken = default)
        where T : class
    {
        CancellationToken sessionToken = _operationToken.Value;
        // Scope every read and existing mutation to the originating Admin session.
        if (!sessionToken.CanBeCanceled || _session is null || sessionToken != _session.Token)
            throw new OperationCanceledException("Phiên quản trị không còn hiệu lực.");
        sessionToken.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken,
            _loadDeadline.Value, cancellationToken);
        JsonElement data = await _send(type, payload, linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        sessionToken.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        if (ResponseMetadata.ReadStatus(data) == false)
            throw new InvalidOperationException(
                ResponseMetadata.ReadString(data, "message") ?? "Server đã từ chối yêu cầu.");
        return data.Deserialize<T>(JsonOptions)
            ?? throw new InvalidDataException(
                $"Server không trả dữ liệu {typeof(T).Name} hợp lệ.");
    }

    private CustomerSummary SelectedCustomer()
    {
        DataGridViewRow row = SelectedRow(_customers, "Hãy chọn khách hàng.");
        return row.Tag as CustomerSummary
            ?? throw new InvalidOperationException("Không đọc được khách hàng đã chọn.");
    }

    private HourPackageSummary SelectedPackage()
    {
        DataGridViewRow row = SelectedRow(_packages, "Hãy chọn gói giờ.");
        int id = Convert.ToInt32(row.Cells["Id"].Value);
        return _packageItems.Single(item => item.Id == id);
    }

    private ServiceItemSummary SelectedInventoryItem()
    {
        DataGridViewRow row = SelectedRow(_inventory, "Hãy chọn mặt hàng/dịch vụ.");
        return row.Tag as ServiceItemSummary
            ?? throw new InvalidOperationException("Không đọc được mặt hàng đã chọn.");
    }

    private InvoiceSummary SelectedInvoice()
    {
        DataGridViewRow row = SelectedRow(_invoices, "Hãy chọn hóa đơn.");
        return row.Tag as InvoiceSummary
            ?? throw new InvalidOperationException("Không đọc được hóa đơn đã chọn.");
    }

    private MachineAdminSummary SelectedMachine()
    {
        DataGridViewRow row = SelectedRow(_machines, "Hãy chọn máy trạm.");
        return row.Tag as MachineAdminSummary
            ?? throw new InvalidOperationException("Không đọc được máy trạm đã chọn.");
    }

    private static DataGridViewRow SelectedRow(DataGridView grid, string message) =>
        grid.CurrentRow ?? throw new InvalidOperationException(message);

    private static void EnsureSuccess(bool isSuccess, string message)
    {
        if (!isSuccess)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static DataGridView CreateGrid() => new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false,
        RowHeadersVisible = false,
        BackgroundColor = Color.White,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
    };

    private static void ConfigureColumns(
        DataGridView grid,
        params (string Name, string Header, int Width)[] columns)
    {
        foreach ((string name, string header, int width) in columns)
        {
            grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = name,
                HeaderText = header,
                MinimumWidth = Math.Min(width, 80),
                FillWeight = width
            });
        }
    }

    private static void SelectFirst(DataGridView grid)
    {
        if (grid.Rows.Count > 0)
        {
            grid.Rows[0].Selected = true;
            grid.CurrentCell = grid.Rows[0].Cells[0];
        }
    }
}
