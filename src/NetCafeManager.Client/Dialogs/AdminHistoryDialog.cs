using System.Text.Json;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Customers;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Dialogs;

internal sealed class AdminHistoryDialog : Form
{
    public AdminHistoryDialog(
        string username,
        IReadOnlyList<TopUpHistoryItem> topUps,
        IReadOnlyList<BalanceRefundHistoryItem> refunds)
    {
        Text = $"Lịch sử giao dịch - {username}";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(900, 520);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(CreatePage(
            "Nạp tiền",
            topUps.Select(item => new object[]
            {
                item.TransactionId,
                item.PackageName,
                item.HoursAdded,
                $"{item.Amount:N0} đ",
                item.PerformedBy,
                item.CreatedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
                item.Note ?? string.Empty
            }),
            "Mã", "Gói", "Giờ", "Số tiền", "Người thực hiện", "Thời điểm", "Ghi chú"));
        tabs.TabPages.Add(CreatePage(
            "Hoàn tiền",
            refunds.Select(item => new object[]
            {
                item.TransactionId,
                $"{item.Amount:N0} đ",
                item.Method,
                item.Reason,
                item.PerformedBy,
                item.CreatedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm")
            }),
            "Mã", "Số tiền", "Phương thức", "Lý do", "Người thực hiện", "Thời điểm"));
        Controls.Add(tabs);
    }

    private static TabPage CreatePage(
        string title,
        IEnumerable<object[]> rows,
        params string[] columns)
    {
        var page = new TabPage(title) { Padding = new Padding(8) };
        DataGridView grid = new()
        {
            Dock = DockStyle.Fill,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            RowHeadersVisible = false
        };
        foreach (string column in columns)
        {
            grid.Columns.Add(column, column);
        }
        foreach (object[] row in rows)
        {
            grid.Rows.Add(row);
        }
        page.Controls.Add(grid);
        return page;
    }
}
