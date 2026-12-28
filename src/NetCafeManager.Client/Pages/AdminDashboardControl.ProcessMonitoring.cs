using NetCafeManager.Client.Dialogs;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Monitoring;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;
using NetCafeManager.Shared.Statistics;

namespace NetCafeManager.Client.Pages;

internal sealed partial class AdminDashboardControl
{
    private readonly DataGridView _processes = CreateGrid();
    private readonly DataGridView _policies = CreateGrid();
    private readonly DataGridView _accountStatistics = CreateGrid();
    private readonly DataGridView _machineStatistics = CreateGrid();
    private readonly ComboBox _processMachine = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly Label _statisticsTotals = new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4, 6, 4, 10) };
    private TabPage? _processPage;
    private bool _updatingMachineFilter;
    private bool _policyTarget;
    private sealed record MachineChoice(int Id, string Name)
    {
        public override string ToString() => Name;
    }

    private void ClearFeatureData()
    {
        foreach (var grid in new[] { _processes, _policies, _accountStatistics, _machineStatistics }) grid.Rows.Clear();
        _updatingMachineFilter = true;
        try { _processMachine.Items.Clear(); }
        finally { _updatingMachineFilter = false; }
        _policyTarget = false;
        _statisticsTotals.Text = "Chưa tải thống kê";
    }

    private static GroupBox GridGroup(string title, DataGridView grid)
    {
        var group = new GroupBox { Text = title, Dock = DockStyle.Fill, Padding = new Padding(6, 20, 6, 6) };
        group.Controls.Add(grid);
        return group;
    }

    private static SplitContainer GridSplit(string topTitle, DataGridView top, string bottomTitle, DataGridView bottom)
    {
        var split = new SplitContainer { Size = new Size(900, 420), Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
            SplitterDistance = 200, Panel1MinSize = 70, Panel2MinSize = 70 };
        split.Panel1.Controls.Add(GridGroup(topTitle, top));
        split.Panel2.Controls.Add(GridGroup(bottomTitle, bottom));
        return split;
    }

    private TabPage BuildProcessMonitoringTab()
    {
        ConfigureColumns(_processes, ("Machine", "Máy", 100), ("Username", "Tài khoản", 115), ("Pid", "PID", 65),
            ("Name", "Chương trình", 150), ("Title", "Tiêu đề cửa sổ", 180), ("State", "Trạng thái", 100),
            ("Mode", "Chế độ", 145), ("At", "Lần báo cáo", 145));
        ConfigureColumns(_policies, ("Id", "Mã", 55), ("Type", "Loại", 80), ("Value", "Chương trình / giá trị", 180),
            ("Mode", "Chế độ", 150), ("Active", "Trạng thái", 110), ("Creator", "Người tạo", 110));
        var body = new Panel { Dock = DockStyle.Fill };
        var filter = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 6) };
        filter.Controls.Add(new Label { Text = "Máy trạm:", AutoSize = true, Padding = new Padding(0, 5, 4, 0) });
        filter.Controls.Add(_processMachine);
        body.Controls.Add(GridSplit("Tiến trình đang chạy — chọn một dòng để chặn / cho phép", _processes,
            "Chính sách — chọn một dòng để chặn / cho phép", _policies));
        body.Controls.Add(filter);
        _processes.Enter += (_, _) => _policyTarget = false;
        _policies.Enter += (_, _) => _policyTarget = true;
        var page = CreateTab("Tiến trình & Chặn", body, ("Làm mới", LoadMonitoringAsync),
            ("Thêm chương trình chặn", AddBlockPolicyAsync), ("Chặn / Cho phép dòng chọn", ToggleSelectedPolicyAsync),
            ("Nhật ký vi phạm", ShowViolationsAsync));
        _processPage = page;
        _processMachine.SelectedIndexChanged += async (_, _) =>
        {
            if (!_updatingMachineFilter && _session is not null && _processPage is { } current)
                await RunAsync(current, LoadMonitoringAsync, true);
        };
        return page;
    }

    private int ProcessComputerId => (_processMachine.SelectedItem as MachineChoice)?.Id ?? 0;

    private async Task LoadMonitoringAsync()
    {
        var machines = await SendAsync<List<MachineAdminSummary>>(NetworkMessageTypes.AdminMachineList, new { });
        int selected = ProcessComputerId;
        _updatingMachineFilter = true;
        try
        {
            _processMachine.Items.Clear();
            _processMachine.Items.Add(new MachineChoice(0, "Tất cả máy online"));
            foreach (var machine in machines.OrderBy(x => x.Name))
                _processMachine.Items.Add(new MachineChoice(machine.Id, machine.Name));
            _processMachine.SelectedItem = _processMachine.Items.Cast<MachineChoice>().FirstOrDefault(x => x.Id == selected)
                ?? _processMachine.Items[0];
        }
        finally { _updatingMachineFilter = false; }
        var processes = await SendAsync<List<ClientRunningProcessView>>(NetworkMessageTypes.AdminProcessSnapshotList,
            new AdminProcessSnapshotRequest(ProcessComputerId));
        var policies = await SendAsync<List<BlockPolicySummary>>(NetworkMessageTypes.AdminBlockPolicyList, new { });
        SetRows(_processes, processes, x => $"{x.ComputerId}:{x.ProcessId}", x => [x.ComputerName, x.Username ?? "—", x.ProcessId,
            x.ProcessName, x.WindowTitle ?? "", x.IsBlocked ? "Bị chặn" : "Được phép", x.PolicyMode is { } mode ? PolicyModeText(mode) : "—", LocalTime(x.ReportedAt)],
            x => x.IsBlocked ? Color.FromArgb(254, 226, 226) : Color.FromArgb(220, 252, 231));
        SetRows(_policies, policies, x => x.Id, x => [x.Id, x.Type == BlockPolicyTypes.Process ? "Tiến trình" : "Website", x.Value,
            PolicyModeText(x.Mode), x.IsActive ? "Đang chặn" : "Được phép", x.CreatedByUsername],
            x => x.IsActive ? Color.FromArgb(254, 226, 226) : Color.FromArgb(220, 252, 231));
    }

    private static string PolicyModeText(string mode) => mode switch
    {
        BlockPolicyModes.BlockAndKill => "Chặn & tự đóng", BlockPolicyModes.WarnOnly => "Chỉ cảnh báo", _ => mode
    };

    private async Task AddBlockPolicyAsync()
    {
        using var dialog = new AdminInputDialog("Thêm chương trình chặn");
        var name = dialog.AddText("Tên file chương trình (ví dụ cheatengine.exe)");
        var mode = dialog.AddCombo("Chế độ", new[] { BlockPolicyModes.BlockAndKill, BlockPolicyModes.WarnOnly }, PolicyModeText);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        var result = await SendAsync<AdminResult<BlockPolicySummary>>(NetworkMessageTypes.AdminBlockPolicySave,
            new SaveBlockPolicyRequest(null, name.Text, (string)mode.SelectedItem!, true));
        EnsureSuccess(result.IsSuccess, result.Message);
        _setStatus(result.Message, false);
        await LoadMonitoringAsync();
    }

    private async Task ToggleSelectedPolicyAsync()
    {
        ToggleBlockPolicyRequest request;
        if (_policyTarget)
        {
            var policy = SelectedItem<BlockPolicySummary>(_policies, "Hãy chọn chính sách.");
            if (policy.Type != BlockPolicyTypes.Process)
                throw new InvalidOperationException("Thao tác này chỉ áp dụng cho chính sách tiến trình.");
            request = new ToggleBlockPolicyRequest(policy.Id, null, !policy.IsActive, policy.Mode);
        }
        else
        {
            var process = SelectedItem<ClientRunningProcessView>(_processes, "Hãy chọn tiến trình ở bảng trên hoặc chính sách ở bảng dưới.");
            request = new ToggleBlockPolicyRequest(process.BlockPolicyId, process.ProcessName, !process.IsBlocked,
                process.PolicyMode ?? BlockPolicyModes.BlockAndKill);
        }
        var result = await SendAsync<AdminResult<BlockPolicySummary>>(NetworkMessageTypes.AdminBlockPolicyToggle, request);
        EnsureSuccess(result.IsSuccess, result.Message);
        _setStatus(result.Message, false);
        await LoadMonitoringAsync();
    }

    private async Task ShowViolationsAsync()
    {
        var items = await SendAsync<List<PolicyViolationSummary>>(NetworkMessageTypes.AdminViolationList,
            new PolicyViolationFilterRequest(ProcessComputerId));
        using var dialog = new AdminHistoryDialog("Vi phạm", Array.Empty<TopUpHistoryItem>(), Array.Empty<BalanceRefundHistoryItem>());
        // Giữ API của AdminHistoryDialog; file dùng chung thuộc phạm vi của AI khác.
        foreach (var control in dialog.Controls.Cast<Control>().ToArray()) control.Dispose();
        dialog.Text = "Nhật ký vi phạm";
        var grid = CreateGrid();
        ConfigureColumns(grid, ("Id", "Mã", 55), ("Machine", "Máy", 100), ("User", "Tài khoản", 110),
            ("Process", "Chương trình vi phạm", 170), ("Mode", "Chế độ", 140), ("Action", "Hành động xử lý", 150), ("At", "Thời điểm", 145));
        SetRows(grid, items, x => x.Id, x => [x.Id, x.ComputerName, x.Username ?? "—", x.DetectedValue,
            PolicyModeText(x.PolicyMode), ViolationActionText(x.ActionTaken), LocalTime(x.DetectedAt)]);
        dialog.Controls.Add(grid);
        dialog.ShowDialog(FindForm());
    }

    private static string ViolationActionText(string action) => action switch
    {
        ViolationActions.Warned => "Đã cảnh báo", ViolationActions.BlockedAndTerminated => "Đã chặn và đóng",
        ViolationActions.TerminateFailed => "Không đóng được", _ => action
    };

    private TabPage BuildStatisticsTab()
    {
        ConfigureColumns(_accountStatistics, ("User", "Tài khoản", 110), ("FullName", "Họ tên", 140), ("Balance", "Số dư hiện tại", 105),
            ("Sessions", "Số phiên", 70), ("Minutes", "Tổng phút chơi", 100), ("Usage", "Tiền giờ", 105),
            ("Service", "Tiền dịch vụ", 105), ("TopUp", "Tổng nạp", 105), ("Violations", "Số vi phạm", 80));
        ConfigureColumns(_machineStatistics, ("Machine", "Tên máy", 110), ("Status", "Trạng thái", 100), ("Sessions", "Số phiên", 70),
            ("Minutes", "Tổng phút", 95), ("Usage", "Tiền giờ", 105), ("Commands", "Lệnh từ xa", 85),
            ("Incidents", "Mất kết nối / sự cố", 130), ("Violations", "Số vi phạm", 80));
        var body = new Panel { Dock = DockStyle.Fill };
        // Mỗi bảng một trang con: xếp chồng thì mỗi bảng chỉ còn thấy một, hai dòng.
        var views = new TabControl { Dock = DockStyle.Fill };
        foreach (var (title, grid) in new[] { ("Theo tài khoản", _accountStatistics), ("Theo máy trạm", _machineStatistics) })
        {
            var view = new TabPage(title) { Padding = new Padding(4) };
            view.Controls.Add(grid);
            views.TabPages.Add(view);
        }
        body.Controls.Add(views);
        body.Controls.Add(_statisticsTotals);
        return CreateTab("Thống kê", body, ("Làm mới", LoadStatisticsAsync));
    }

    private async Task LoadStatisticsAsync()
    {
        var overview = await SendAsync<UsageStatisticsOverview>(NetworkMessageTypes.AdminStatisticsOverview, new StatisticsQueryRequest());
        _statisticsTotals.Text = $"Tổng số phiên: {overview.TotalSessions:N0}  |  Tổng giờ sử dụng: {overview.TotalHours:N2}  |  Doanh thu tiền giờ: {Money(overview.TotalUsageRevenue)}\n" +
            $"Doanh thu dịch vụ: {Money(overview.TotalServiceRevenue)}  |  Tổng tiền nạp: {Money(overview.TotalTopUpAmount)}  |  Tổng vi phạm: {overview.TotalViolations:N0}\n" +
            $"Cập nhật: {LocalTime(overview.GeneratedAt)}";
        SetRows(_accountStatistics, overview.ByAccount, x => x.AccountId, x => [x.Username, x.FullName, Money(x.CurrentBalance),
            x.SessionCount, x.TotalMinutes.ToString("N1"), Money(x.TotalUsageCost), Money(x.TotalServiceCost), Money(x.TotalTopUpAmount), x.ViolationCount]);
        SetRows(_machineStatistics, overview.ByMachine, x => x.ComputerId, x => [x.ComputerName, MachineStatusText(x.CurrentStatus),
            x.SessionCount, x.TotalMinutes.ToString("N1"), Money(x.TotalUsageCost), x.RemoteCommandCount, x.DisconnectOrIncidentCount, x.ViolationCount]);
    }
}
