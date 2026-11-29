using System;
using System.Drawing;
using System.Windows.Forms;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

// Scaffold only. Do not register this page until the Server supports self-registration.
internal sealed class RegistrationControl : UserControl
{
    public RegistrationControl()
    {
        Dock = DockStyle.Fill;
        TableLayoutPanel page = NewPage("ĐĂNG KÝ", "Chức năng tự đăng ký chưa được tích hợp phía Server.");
        AddItem(page, Hint("Hiện tại tài khoản khách hàng được tạo bởi quản trị viên."));
        Controls.Add(page);
    }
}
