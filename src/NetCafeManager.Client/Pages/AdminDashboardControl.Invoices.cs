using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Networking;

namespace NetCafeManager.Client.Pages;

/// <summary>Lập hóa đơn từ danh sách phiên đã kết thúc, và xác nhận đã thanh toán.</summary>
internal sealed partial class AdminDashboardControl
{
    private async Task CreateInvoiceAsync()
    {
        var sessions = await SendAsync<List<UninvoicedSessionSummary>>(NetworkMessageTypes.AdminInvoiceSessionList, new { });
        if (AskForSession(sessions) is not { } sessionId) return;

        var result = await SendAsync<InvoiceResult<InvoiceSummary>>(
            NetworkMessageTypes.AdminInvoiceCreate, new CreateInvoiceRequest(sessionId, 0m));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInvoicesAsync();
        SelectRow(_invoices, result.Value?.Id);
        _setStatus(result.Message, false);
    }

    // Hóa đơn đã thanh toán không đổi ngược lại được, vì tiền đã trừ vào số dư từ lúc chơi.
    private async Task ConfirmInvoicePaidAsync()
    {
        InvoiceSummary invoice = SelectedInvoice();
        var result = await SendAsync<InvoiceResult<InvoiceSummary>>(
            NetworkMessageTypes.AdminInvoiceSetStatus, new InvoiceStatusRequest(invoice.Id, InvoiceStatuses.Paid));
        EnsureSuccess(result.IsSuccess, result.Message);
        await LoadInvoicesAsync();
        _setStatus(result.Message, false);
    }

    private long? AskForSession(IReadOnlyList<UninvoicedSessionSummary> sessions)
    {
        var grid = CreateGrid();
        ConfigureColumns(grid, ("Id", "Mã phiên", 75), ("User", "Khách", 130), ("Machine", "Máy", 90), ("Started", "Bắt đầu", 130),
            ("Ended", "Kết thúc", 130), ("Usage", "Tiền giờ", 90), ("Service", "Dịch vụ", 90), ("Total", "Tổng tiền", 95));
        SetRows(grid, sessions, x => x.UsageSessionId, x => [x.UsageSessionId, x.FullName is { Length: > 0 } name ? $"{x.Username} ({name})" : x.Username,
            x.ComputerName, LocalTime(x.StartedAt), LocalTime(x.EndedAt), Money(x.UsageCost), Money(x.ServiceCost), Money(x.UsageCost + x.ServiceCost)]);

        // Ô mã phiên đi theo dòng đang chọn, và vẫn gõ được mã của phiên cũ không còn trong bảng.
        var code = new NumericUpDown
        {
            Minimum = 0, Maximum = 9_999_999_999m, Width = 130, Margin = new Padding(0, 5, 16, 0),
            Value = sessions.Count > 0 ? sessions[0].UsageSessionId : 0, AccessibleName = "Mã phiên"
        };
        var accept = new Button { Text = "Lập hóa đơn", DialogResult = DialogResult.OK, AutoSize = true, Enabled = code.Value > 0 };
        var cancel = new Button { Text = "Hủy", DialogResult = DialogResult.Cancel, AutoSize = true };
        code.ValueChanged += (_, _) => accept.Enabled = code.Value > 0;
        code.TextChanged += (_, _) => accept.Enabled = long.TryParse(code.Text, out long typed) && typed > 0;

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 10, 0, 0) };
        bottom.Controls.Add(new Label { Text = "Mã phiên:", AutoSize = true, Margin = new Padding(0, 9, 6, 0) });
        bottom.Controls.AddRange([code, accept, cancel]);

        using var dialog = new Form
        {
            Text = "Lập hóa đơn từ phiên đã kết thúc", StartPosition = FormStartPosition.CenterParent, AutoScaleMode = AutoScaleMode.Font, Font = Font,
            ClientSize = new Size(940, 460), MinimumSize = new Size(640, 320), MinimizeBox = false, ShowInTaskbar = false, Padding = new Padding(10),
            AcceptButton = accept, CancelButton = cancel
        };
        dialog.Controls.Add(grid);
        dialog.Controls.Add(bottom);
        dialog.Controls.Add(new Label
        {
            Text = sessions.Count == 0
                ? "Chưa có phiên nào đã kết thúc mà thiếu hóa đơn."
                : "Chọn phiên cần lập hóa đơn. Bảng hiện tối đa 200 phiên mới nhất; phiên cũ hơn thì nhập mã phiên ở dưới.",
            Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 8)
        });
        grid.SelectionChanged += (_, _) =>
        {
            if (grid.CurrentRow?.Tag is UninvoicedSessionSummary session) code.Value = session.UsageSessionId;
        };
        grid.CellDoubleClick += (_, clicked) =>
        {
            if (clicked.RowIndex >= 0) accept.PerformClick();
        };
        return dialog.ShowDialog(FindForm()) == DialogResult.OK && code.Value > 0 ? (long)code.Value : null;
    }
}
