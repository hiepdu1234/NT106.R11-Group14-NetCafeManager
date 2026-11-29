using System;
using System.Drawing;
using System.Windows.Forms;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

// Scaffold only: separate from the existing password-recovery OTP flow.
internal sealed class RegistrationOtpControl : UserControl
{
    public RegistrationOtpControl()
    {
        Dock = DockStyle.Fill;
        TableLayoutPanel page = NewPage("XÁC MINH ĐĂNG KÝ", "Chờ giao thức OTP đăng ký từ Server.");
        AddItem(page, Hint("Chưa hỗ trợ gửi hoặc xác minh OTP đăng ký."));
        Controls.Add(page);
    }
}
