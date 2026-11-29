using System;
using System.Drawing;
using System.Windows.Forms;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class ClientDashboardControl : UserControl
{
    internal Label WelcomeLabel { get; } = Hint("");
    internal Label SessionLabel { get; } = Hint("");
    internal DataGridView ProductGrid { get; } = new()
    {
        Dock = DockStyle.Top,
        Height = 220,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false,
        RowHeadersVisible = false
    };
    internal NumericUpDown PurchaseQuantity { get; } = new()
    {
        Minimum = 1,
        Maximum = 1000,
        Value = 1,
        Width = 110,
        Font = new Font("Segoe UI", 11),
        ThousandsSeparator = true
    };
    internal Button PurchaseButton { get; } = NewButton("Mua bằng số dư", isPrimary: true);
    internal Button RefreshProductsButton { get; } = NewButton("Làm mới sản phẩm");
    internal Button LogoutButton { get; } = NewButton("Kết thúc phiên và đăng xuất", isPrimary: true);
    public event EventHandler? PurchaseRequested;
    public event EventHandler? RefreshProductsRequested;
    public event EventHandler? LogoutRequested;

    public ClientDashboardControl()
    {
        Dock = DockStyle.Fill;
        TableLayoutPanel clientDashboard = NewPage(
            "GIAO DIỆN KHÁCH HÀNG", "Phiên sử dụng được tính và lưu trên Server.");
        AddItem(clientDashboard, WelcomeLabel);
        AddItem(clientDashboard, SessionLabel);
        AddItem(clientDashboard, Hint("CHỌN SẢN PHẨM VÀ MUA BẰNG SỐ DƯ"));
        ProductGrid.Columns.Add("Id", "Mã");
        ProductGrid.Columns.Add("Name", "Sản phẩm");
        ProductGrid.Columns.Add("UnitPrice", "Đơn giá");
        ProductGrid.Columns.Add("StockQuantity", "Tồn kho");
        AddItem(clientDashboard, ProductGrid);
        var purchaseRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Padding = new Padding(0, 8, 0, 8) };
        purchaseRow.Controls.Add(new Label { Text = "Số lượng:", AutoSize = true, Padding = new Padding(0, 8, 8, 0) });
        purchaseRow.Controls.Add(PurchaseQuantity);
        purchaseRow.Controls.Add(PurchaseButton);
        purchaseRow.Controls.Add(RefreshProductsButton);
        AddItem(clientDashboard, purchaseRow);
        AddItem(clientDashboard, LogoutButton);
        Controls.Add(clientDashboard);
        PurchaseButton.Click += (_, _) => PurchaseRequested?.Invoke(this, EventArgs.Empty);
        RefreshProductsButton.Click += (_, _) => RefreshProductsRequested?.Invoke(this, EventArgs.Empty);
        LogoutButton.Click += (_, _) => LogoutRequested?.Invoke(this, EventArgs.Empty);
    }
}
