using NetCafeManager.Client.Dialogs;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.Client.Pages;

/// <summary>Tab Cập nhật: phiên bản, tiến độ và lỗi của từng máy, gửi bản mới hoặc bản cũ đã ký.</summary>
internal sealed partial class AdminDashboardControl
{
    private const int UpdatePollMilliseconds = 3_000;
    private const string NoPackagesText = "Chưa tải danh sách gói";

    private readonly DataGridView _updates = CreateGrid();
    private readonly Label _updateSummary = new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4, 2, 4, 8), Text = NoPackagesText };
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = UpdatePollMilliseconds };
    private TabPage? _updatePage;
    private UpdateOverview? _updateOverview;
    private bool _updatePolling;

    private TabPage BuildUpdateTab()
    {
        ConfigureColumns(_updates, ("Name", "Tên máy", 100), ("DeviceType", "Loại máy", 90), ("Version", "Đang chạy", 80), ("Connection", "Kết nối", 85),
            ("Target", "Bản gửi", 80), ("State", "Tình trạng", 190), ("Detail", "Chi tiết", 260), ("RequestedBy", "Người gửi", 95), ("ChangedAt", "Thay đổi lúc", 105));
        WrapCells(_updates);
        var body = new Panel { Dock = DockStyle.Fill };
        body.Controls.Add(_updates);
        body.Controls.Add(_updateSummary);
        _updatePage = CreateTab("Cập nhật", body, ("Làm mới", LoadUpdatesAsync), ("Gửi bản cập nhật", SendUpdateAsync),
            ("Quay lại bản cũ", SendOlderVersionAsync), ("Hủy cập nhật", CancelUpdateAsync), ("Các gói trên Server", ShowPackagesAsync));
        _updateTimer.Tick += async (_, _) => await PollUpdatesAsync();
        return _updatePage;
    }

    private static void WrapCells(DataGridView grid)
    {
        grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        foreach (DataGridViewColumn column in grid.Columns) column.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
    }

    private void ClearUpdates()
    {
        _updateTimer.Stop();
        _updateOverview = null;
        _updates.Rows.Clear();
        _updateSummary.Text = NoPackagesText;
    }

    // Chỉ hỏi liên tục khi đang mở tab và còn máy chưa xong.
    private async Task PollUpdatesAsync()
    {
        if (_session is not { } session || _updatePolling || _tabs.SelectedTab != _updatePage) return;
        _updatePolling = true;
        try
        {
            _operationToken.Value = session.Token;
            await LoadUpdatesAsync();
        }
        catch (Exception)
        {
            // Lần sau hỏi lại.
        }
        finally
        {
            _updatePolling = false;
        }
    }

    private async Task LoadUpdatesAsync()
    {
        var overview = await SendAsync<UpdateOverview>(NetworkMessageTypes.AdminUpdateOverview, new { });
        _updateOverview = overview;
        var versions = UsablePackages(overview).Select(x => x.Version).ToList();
        _updateSummary.Text = overview.Directory is null
            ? "Máy chủ chưa bật cập nhật máy khách."
            : $"Gói đã ký trên Server: {(versions.Count == 0 ? "chưa có" : string.Join(", ", versions))}  |  Thư mục: {overview.Directory}\n" +
              "Máy tự tải về trước và chỉ cài khi không có ai đăng nhập.";
        SetRows(_updates, overview.Machines, x => x.ComputerId,
            x => [x.MachineName, DeviceTypeText(x.DeviceType), x.Version ?? "—", x.IsConnected ? "Đang nối" : "Không nối", x.TargetVersion ?? "",
                UpdateStateText(x), UpdateDetailText(x), x.RequestedBy ?? "", x.ChangedAt is { } at ? LocalTime(at) : ""], UpdateColor);
        _updateTimer.Enabled = overview.Machines.Any(x => UpdateStates.IsOpen(x.State));
    }

    private async Task SendUpdateAsync()
    {
        await LoadUpdatesAsync();
        var packages = UsablePackages(_updateOverview!).ToArray();
        EnsureSuccess(packages.Length > 0, "Trên Server chưa có gói cập nhật hợp lệ. Bấm \"Các gói trên Server\" để xem lý do.");
        var machines = _updateOverview!.Machines.Where(x => x.CanUpdate).ToArray();
        EnsureSuccess(machines.Length > 0, $"Chưa có máy nào tự cập nhật được. Hãy cài tay bản {UpdateVersions.FirstWithUpdates} trở lên một lần.");

        using var dialog = new AdminInputDialog("Gửi bản cập nhật cho máy", "Gửi");
        var package = dialog.AddCombo("Phiên bản", packages, PackageText);
        var chosen = dialog.AddCheckedList("Máy nhận", machines, x => $"{x.MachineName} (đang chạy {x.Version ?? "chưa rõ"})");
        void SelectOutdated()
        {
            for (int i = 0; i < machines.Length; i++) chosen.SetItemChecked(i, machines[i].Version != ((UpdatePackageSummary)package.SelectedItem!).Version);
        }
        package.SelectedIndexChanged += (_, _) => SelectOutdated();
        SelectOutdated();
        var notBefore = AddSchedule(dialog);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        int[] ids = [.. chosen.CheckedItems.Cast<MachineUpdateSummary>().Select(x => x.ComputerId)];
        EnsureSuccess(ids.Length > 0, "Hãy chọn ít nhất một máy.");
        await StartUpdateAsync((UpdatePackageSummary)package.SelectedItem!, ids, notBefore);
    }

    private async Task SendOlderVersionAsync()
    {
        int id = SelectedUpdate().ComputerId;
        await LoadUpdatesAsync();
        var machine = _updateOverview!.Machines.Single(x => x.ComputerId == id);
        var running = UpdateVersions.TryParse(machine.Version);
        var older = UsablePackages(_updateOverview).Where(x => running is null || UpdateVersions.TryParse(x.Version) < running).ToArray();
        EnsureSuccess(older.Length > 0, $"Trên Server không có gói nào cũ hơn bản {machine.Version} mà {machine.MachineName} đang chạy.");

        using var dialog = new AdminInputDialog($"Quay lại bản cũ - {machine.MachineName}", "Gửi");
        var package = dialog.AddCombo($"Phiên bản (đang chạy {machine.Version ?? "chưa rõ"})", older, PackageText);
        var notBefore = AddSchedule(dialog);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        await StartUpdateAsync((UpdatePackageSummary)package.SelectedItem!, [id], notBefore);
    }

    private static DateTimePicker AddSchedule(AdminInputDialog dialog) =>
        dialog.AddMoment("Hẹn giờ cài. Không hẹn thì cài ngay khi máy trống.", DateTime.Today.AddDays(1).AddHours(2));

    private async Task StartUpdateAsync(UpdatePackageSummary package, int[] ids, DateTimePicker notBefore)
    {
        DateTimeOffset? time = notBefore.Enabled ? new DateTimeOffset(notBefore.Value) : null;
        EnsureSuccess(time is null || time > DateTimeOffset.Now, "Giờ hẹn đã qua. Hãy chọn thời điểm khác hoặc bỏ đánh dấu.");
        var result = await SendAsync<AdminResult<IReadOnlyList<string>>>(NetworkMessageTypes.AdminUpdateStart, new StartUpdateRequest(package.Version, ids, time));
        EnsureSuccess(result.IsSuccess, result.Message);
        _setStatus(result.Message, false);
        await LoadUpdatesAsync();
    }

    private async Task CancelUpdateAsync()
    {
        var machine = SelectedUpdate();
        EnsureSuccess(UpdateStates.IsOpen(machine.State), $"{machine.MachineName} không có bản cập nhật nào đang chờ.");
        if (!ConfirmCommandDialog.Show(FindForm(), $"Hủy bản {machine.TargetVersion} đang chờ của máy {machine.MachineName}?")) return;
        var result = await SendAsync<AdminResult<int>>(NetworkMessageTypes.AdminUpdateCancel, new CancelUpdateRequest([machine.ComputerId]));
        EnsureSuccess(result.IsSuccess, result.Message);
        _setStatus(result.Message, false);
        await LoadUpdatesAsync();
    }

    private async Task ShowPackagesAsync()
    {
        await LoadUpdatesAsync();
        EnsureSuccess(_updateOverview!.Directory is not null, "Máy chủ chưa bật cập nhật máy khách.");
        var grid = CreateGrid();
        ConfigureColumns(grid, ("File", "Tên gói", 235), ("Version", "Phiên bản", 75), ("Minimum", "Bản tối thiểu", 80), ("Size", "Dung lượng", 80),
            ("At", "Ký lúc", 105), ("Notes", "Ghi chú", 170), ("State", "Kiểm tra", 210));
        WrapCells(grid);
        SetRows(grid, _updateOverview.Packages, x => x.FileName, x => [Path.GetFileNameWithoutExtension(x.FileName), x.Version ?? "", x.MinimumVersion ?? "",
            x.Bytes == 0 ? "" : $"{x.Bytes / 1048576.0:N1} MB", x.CreatedAt is { } at ? LocalTime(at) : "", x.Notes ?? "",
            x.Problem ?? "Chữ ký và mã băm đúng"], x => x.Problem is null ? Color.Honeydew : Color.MistyRose);
        ShowList("Các gói cập nhật trên Server", $"Thư mục trên máy chủ: {_updateOverview.Directory}\n" +
            "Gói chỉ được thêm trực tiếp trên máy chủ, bằng công cụ ký của nhóm phát hành. Mỗi máy tự kiểm tra lại trước khi cài.", grid);
    }

    private MachineUpdateSummary SelectedUpdate() => SelectedItem<MachineUpdateSummary>(_updates, "Hãy chọn máy.");

    private static IEnumerable<UpdatePackageSummary> UsablePackages(UpdateOverview overview) =>
        overview.Packages.Where(x => x.Problem is null).OrderByDescending(x => UpdateVersions.TryParse(x.Version));

    private static string PackageText(UpdatePackageSummary package) =>
        package.Version + (package.Notes is null ? "" : $" - {package.Notes}");

    private static string UpdateStateText(MachineUpdateSummary machine) => machine.State switch
    {
        null => "",
        UpdateStates.Waiting => machine.IsConnected ? "Chờ máy nhận" : "Chờ máy nối lại",
        UpdateStates.Downloading => $"Đang tải {machine.Percent}%",
        UpdateStates.Ready when machine.NotBefore > DateTimeOffset.Now => $"Đã tải xong, cài từ {machine.NotBefore.Value.ToLocalTime():HH:mm dd/MM}",
        UpdateStates.Ready => "Đã tải xong, chờ máy trống",
        UpdateStates.Installing => "Đang cài",
        UpdateStates.Succeeded => "Thành công",
        UpdateStates.Failed => "Thất bại, vẫn dùng bản cũ",
        UpdateStates.RolledBack => "Đã tự quay lại bản cũ",
        UpdateStates.Cancelled => "Đã hủy",
        _ => machine.State
    };

    private static string UpdateDetailText(MachineUpdateSummary machine)
    {
        string error = UpdateErrors.Describe(machine.ErrorCode);
        return machine.CanUpdate ? error : $"Bản này chưa biết tự cập nhật, cần cài tay một lần. {error}".TrimEnd();
    }

    private static Color UpdateColor(MachineUpdateSummary machine) => machine.State switch
    {
        UpdateStates.Succeeded => Color.Honeydew,
        UpdateStates.Failed or UpdateStates.RolledBack => Color.FromArgb(254, 226, 226),
        _ when UpdateStates.IsOpen(machine.State) => Color.FromArgb(254, 249, 195),
        _ => machine.IsConnected ? Color.White : Color.Gainsboro
    };
}
