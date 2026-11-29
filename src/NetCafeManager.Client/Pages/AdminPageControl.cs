using System;
using System.Drawing;
using System.Windows.Forms;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class AdminPageControl : UserControl
{
    internal Label WelcomeLabel { get; } = Hint("");
    internal Button LogoutButton { get; } = NewButton("Đăng xuất", isPrimary: true);
    internal AdminDashboardControl Dashboard { get; }
    public event EventHandler? LogoutRequested;

    public AdminPageControl(AdminDashboardControl dashboard)
    {
        Dashboard = dashboard ?? throw new ArgumentNullException(nameof(dashboard));
        Dock = DockStyle.Fill;
        TableLayoutPanel page = NewPage("QUẢN TRỊ MÁY CHỦ", "Mọi thao tác quản trị vẫn được Server kiểm tra quyền.");
        AddItem(page, WelcomeLabel);
        AddItem(page, Dashboard);
        AddItem(page, LogoutButton);
        Controls.Add(page);
        LogoutButton.Click += (_, _) => LogoutRequested?.Invoke(this, EventArgs.Empty);
    }
}
