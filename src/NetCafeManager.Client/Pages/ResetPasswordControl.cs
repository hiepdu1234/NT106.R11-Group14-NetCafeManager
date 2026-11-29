using System;
using System.Drawing;
using System.Windows.Forms;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class ResetPasswordControl : UserControl
{
    internal TextBox NewPasswordInput { get; } = NewTextBox("Mật khẩu mới", isPassword: true);
    internal TextBox ConfirmPasswordInput { get; } = NewTextBox("Xác nhận mật khẩu mới", isPassword: true);
    private readonly CheckBox _showPasswords = NewCheckBox("Hiện mật khẩu");
    internal Button ResetButton { get; } = NewButton("Đặt lại mật khẩu", isPrimary: true);
    internal Button BackButton { get; } = NewButton("Quay lại");
    public event EventHandler? ResetRequested;
    public event EventHandler? BackRequested;

    public ResetPasswordControl()
    {
        Dock = DockStyle.Fill;
        NewPasswordInput.MaxLength = 64;
        ConfirmPasswordInput.MaxLength = 64;
        TableLayoutPanel page = NewPage("ĐẶT MẬT KHẨU MỚI", "Mật khẩu mới phải có từ 8 đến 64 ký tự.");
        AddItem(page, Hint("Chỉ được gửi yêu cầu sau khi Server xác minh OTP."));
        AddField(page, "Mật khẩu mới", NewPasswordInput);
        AddField(page, "Nhập lại mật khẩu mới", ConfirmPasswordInput);
        AddItem(page, _showPasswords);
        AddItem(page, ResetButton);
        AddItem(page, BackButton);
        Controls.Add(page);
        _showPasswords.CheckedChanged += (_, _) =>
        {
            bool hide = !_showPasswords.Checked;
            NewPasswordInput.UseSystemPasswordChar = hide;
            ConfirmPasswordInput.UseSystemPasswordChar = hide;
        };
        ResetButton.Click += (_, _) => ResetRequested?.Invoke(this, EventArgs.Empty);
        BackButton.Click += (_, _) => BackRequested?.Invoke(this, EventArgs.Empty);
    }
}
