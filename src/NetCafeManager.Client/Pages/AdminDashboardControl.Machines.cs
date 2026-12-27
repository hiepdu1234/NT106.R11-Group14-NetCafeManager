using NetCafeManager.Client.Dialogs;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Pages;

/// <summary>Chức năng thêm cho tab Máy trạm, chữ hiển thị và phần dùng chung của các bảng.</summary>
internal sealed partial class AdminDashboardControl
{
    private async Task IssueMachineEnrollmentAsync()
    {
        var current = _machines.CurrentRow?.Tag as MachineAdminSummary;
        using var dialog = new AdminInputDialog("Cấp mã ghép máy một lần");
        var name = dialog.AddText("Tên máy trạm", current?.Name ?? "MAY-01");
        var type = dialog.AddCombo("Loại máy (Server lưu lại, máy trạm không tự đổi được)",
            [MachineDeviceTypes.Client, MachineDeviceTypes.Administration], DeviceTypeText);
        type.SelectedItem = current?.DeviceType ?? MachineDeviceTypes.Client;
        // The type goes with the name typed here, not with the row that happens to be selected:
        // a new name is a client machine until the administrator picks something else.
        bool typeChosen = false;
        type.SelectionChangeCommitted += (_, _) => typeChosen = true;
        name.TextChanged += (_, _) =>
        {
            if (typeChosen) return;
            type.SelectedItem = _machines.Rows.Cast<DataGridViewRow>()
                .Select(row => row.Tag).OfType<MachineAdminSummary>()
                .FirstOrDefault(machine => string.Equals(machine.Name, name.Text.Trim(), StringComparison.OrdinalIgnoreCase))
                ?.DeviceType ?? MachineDeviceTypes.Client;
        };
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

    // Trạng thái Cloud không được cản thao tác LAN.
    private async Task ShowCloudSyncStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            var cloud = await SendAsync<CloudSyncStatusSummary>(NetworkMessageTypes.AdminCloudSyncStatus, new CloudSyncStatusRequest(), cancellationToken);
            if (!cloud.IsConfigured)
                foreach (DataGridViewRow row in _machines.Rows) row.Cells["CloudSync"].Value = "Tắt (chế độ LAN)";
        }
        catch (OperationCanceledException) { throw; }
        catch { }
    }

    private static string CloudSyncText(MachineAdminSummary item)
    {
        if (item.CloudSyncedAt is not { } at) return item.StatusVersion > 0 ? "Chờ đồng bộ (dữ liệu mới)" : "Chưa đồng bộ";
        bool stale = item.UpdatedAt is { } updated && updated > at.AddSeconds(1);
        return $"{(stale ? "Dữ liệu cũ" : "Đã đồng bộ")} ({at.ToLocalTime():HH:mm:ss dd/MM})";
    }

    private static string KeyStateText(MachineAdminSummary item) =>
        item.IsKeyRevoked ? "Đã thu hồi" : item.HasProvisionedKey ? "Đã cấp (DB)" : "Chưa ghép DB";

    // Khác màu của máy bảo trì (vàng chanh) và máy gặp sự cố (hồng).
    internal static Color? BalanceWarningColor(string level) => level switch
    {
        BalanceWarningLevels.Minutes15 => Color.FromArgb(255, 226, 183),
        BalanceWarningLevels.Minutes5 or BalanceWarningLevels.Exhausted => Color.FromArgb(254, 202, 202),
        _ => null
    };

    // Lời từ chối của Server; null khi mất kết nối, quá giờ hoặc không rõ lý do.
    private static string? RefusalText(Exception error) =>
        error is IOException or System.Net.Sockets.SocketException or TimeoutException or
            OperationCanceledException or System.Text.Json.JsonException ||
        string.IsNullOrWhiteSpace(error.Message)
            ? null
            : error.Message;

    private static T SelectedItem<T>(DataGridView grid, string message) where T : class =>
        grid.CurrentRow?.Tag as T ?? throw new InvalidOperationException(message);

    private static string Money(decimal value) => $"{value:N0} đ";
    private static string YesNo(bool value) => value ? "Có" : "Không";
    private static string LocalTime(DateTimeOffset value) => value.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss");
    private static string RemainingText(TimeSpan? value) => value is { } time ? $"{Math.Max(0, Math.Ceiling(time.TotalMinutes)):N0} phút" : "—";
    private static string ItemTypeText(string value) => value == ServiceItemTypes.Product ? "Sản phẩm" : "Ngủ qua đêm";
    private static string InvoiceStatusText(string value) => value == InvoiceStatuses.Paid ? "Đã thanh toán" : "Chưa thanh toán";
    private static string InventoryStateText(string value) => value switch
    {
        InventoryStates.Low => "Sắp hết",
        InventoryStates.Normal => "Bình thường",
        _ => "Không áp dụng"
    };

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

    private static string CommandResultText(RemoteCommandSummary command) =>
        command.ErrorCode == RemoteCommandPollDefaults.ExpiredErrorCode
            ? "Hết hạn, máy không nhận hoặc không trả lời"
            : CommandStatusText(command.Status);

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

    // Dòng đang chọn dùng bản đậm hơn của màu nền, để không che mất màu cảnh báo.
    internal static Color SelectedColor(Color back)
    {
        if (back.R == 255 && back.G == 255 && back.B == 255) return Color.FromArgb(191, 219, 254);
        static int Deepen(int channel) => Math.Max(0, 255 - (255 - channel) * 3);
        return Color.FromArgb(Deepen(back.R), Deepen(back.G), Deepen(back.B));
    }

    private sealed record GridPosition(object? Selected, int Column, object? Top, DataGridViewColumn? SortedBy, SortOrder Order);

    private static object? RowId(DataGridViewRow row) => row.Cells["Id"].Value;

    // Nạp lại một bảng không làm mất dòng đang chọn, vị trí cuộn và thứ tự sắp xếp.
    private static GridPosition RememberPosition(DataGridView grid, Func<DataGridViewRow, object?>? key = null)
    {
        key ??= RowId;
        int top = grid.FirstDisplayedScrollingRowIndex;
        return new GridPosition(
            grid.CurrentRow is { } current ? key(current) : null,
            grid.CurrentCell?.ColumnIndex ?? 0,
            top >= 0 ? key(grid.Rows[top]) : null,
            grid.SortedColumn,
            grid.SortOrder);
    }

    private static void RestorePosition(DataGridView grid, GridPosition position, Func<DataGridViewRow, object?>? key = null)
    {
        key ??= RowId;
        foreach (DataGridViewRow row in grid.Rows)
        {
            Color back = row.DefaultCellStyle.BackColor;
            row.DefaultCellStyle.SelectionBackColor = SelectedColor(back.IsEmpty ? Color.White : back);
            row.DefaultCellStyle.SelectionForeColor = Color.Black;
        }
        if (position.SortedBy is not null && position.Order != SortOrder.None)
            grid.Sort(position.SortedBy, position.Order == SortOrder.Ascending
                ? System.ComponentModel.ListSortDirection.Ascending
                : System.ComponentModel.ListSortDirection.Descending);
        grid.ClearSelection();
        if (grid.Rows.Count == 0)
        {
            grid.CurrentCell = null;
            return;
        }

        DataGridViewRow? Find(object? id) => id is null
            ? null
            : grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => Equals(key(row), id));
        DataGridViewRow target = Find(position.Selected) ?? grid.Rows[0];
        grid.CurrentCell = target.Cells[Math.Min(position.Column, grid.Columns.Count - 1)];
        target.Selected = true;
        if (grid.Visible && Find(position.Top) is { } top)
            grid.FirstDisplayedScrollingRowIndex = top.Index;
    }

    // Vừa thêm một dòng thì chọn chính dòng đó, để thao tác kế tiếp không rơi vào dòng cũ.
    private static void SelectRow(DataGridView grid, object? id)
    {
        if (id is null || grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => Equals(RowId(row), id)) is not { } added) return;
        grid.ClearSelection();
        grid.CurrentCell = added.Cells[0];
        added.Selected = true;
    }

    private static void SetRows<T>(DataGridView grid, IEnumerable<T> items, Func<T, object> key, Func<T, object[]> cells, Func<T, Color>? color = null) where T : class
    {
        object? KeyOf(DataGridViewRow row) => row.Tag is T item ? key(item) : null;
        GridPosition position = RememberPosition(grid, KeyOf);
        grid.Rows.Clear();
        foreach (T item in items)
        {
            DataGridViewRow row = grid.Rows[grid.Rows.Add(cells(item))];
            row.Tag = item;
            row.DefaultCellStyle.BackColor = color?.Invoke(item) ?? Color.White;
        }
        RestorePosition(grid, position, KeyOf);
    }
}
