using System;
using System.Drawing;
using System.Windows.Forms;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class AdminPageControl : UserControl
{
    internal Label WelcomeLabel { get; } = Hint("");
    internal Button LogoutButton { get; } = NewButton("Đăng xuất", isPrimary: true);
    internal Button TwoFactorButton { get; } = NewButton("Xác thực hai lớp");
    internal AdminDashboardControl Dashboard { get; }
    public event EventHandler? LogoutRequested;
    public event EventHandler? TwoFactorRequested;

    public AdminPageControl(AdminDashboardControl dashboard)
    {
        Dashboard = dashboard ?? throw new ArgumentNullException(nameof(dashboard));
        Dock = DockStyle.Fill;
        TableLayoutPanel page = NewPage("QUẢN TRỊ MÁY CHỦ", "Mọi thao tác quản trị vẫn được Server kiểm tra quyền.");
        WelcomeLabel.MaximumSize = Size.Empty;
        WelcomeLabel.Anchor = AnchorStyles.Left;
        TwoFactorButton.Size = new Size(170, 34);
        TwoFactorButton.Margin = new Padding(8, 0, 0, 6);
        var top = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.Controls.Add(WelcomeLabel, 0, 0);
        top.Controls.Add(TwoFactorButton, 1, 0);
        AddItem(page, top);
        AddItem(page, Dashboard);
        AddItem(page, LogoutButton);
        Controls.Add(page);
        page.Layout += (_, _) => FitDashboard(page);
        LogoutButton.Click += (_, _) => LogoutRequested?.Invoke(this, EventArgs.Empty);
        TwoFactorButton.Click += (_, _) => TwoFactorRequested?.Invoke(this, EventArgs.Empty);
    }

    // Bảng quản trị cao theo cửa sổ: phóng to thì thấy thêm dòng, cửa sổ nhỏ thì giữ mức tối thiểu và cuộn trang.
    private void FitDashboard(TableLayoutPanel page)
    {
        int others = page.Padding.Vertical + Dashboard.Margin.Vertical +
            page.Controls.Cast<Control>().Where(control => control != Dashboard).Sum(control => control.Height + control.Margin.Vertical);
        int height = Math.Max(Dashboard.MinimumSize.Height, page.ClientSize.Height - others);
        if (Dashboard.Height != height) Dashboard.Height = height;
    }
}
