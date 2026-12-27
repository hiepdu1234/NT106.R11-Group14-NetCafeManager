using System;
using System.Windows.Forms;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class RegistrationPasswordControl : UserControl
{
    internal TextBox PasswordInput { get; } =
        NewTextBox("Mật khẩu", isPassword: true);
    internal TextBox ConfirmInput { get; } =
        NewTextBox("Xác nhận mật khẩu", isPassword: true);
    internal Label ExpiryLabel { get; } = Hint("");
    internal Button CompleteButton { get; } = NewButton("Hoàn tất đăng ký", true);
    internal Button BackButton { get; } = NewButton("Quay lại đăng ký");
    internal Button CancelRegistrationButton { get; } = NewButton("Hủy đăng ký");

    private readonly CheckBox _showPassword = NewCheckBox("Hiện mật khẩu");
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 500 };
    internal event EventHandler? ClockTick;

    public RegistrationPasswordControl()
    {
        Dock = DockStyle.Fill;
        var page = NewPage("TẠO MẬT KHẨU",
            "Bước 3/3 - Nhập mật khẩu từ 8 đến 64 ký tự.");
        AddItem(page, ExpiryLabel);
        AddField(page, "Mật khẩu", PasswordInput);
        AddField(page, "Xác nhận mật khẩu", ConfirmInput);
        AddItem(page, _showPassword);
        AddItem(page, CompleteButton);
        AddItem(page, BackButton);
        AddItem(page, CancelRegistrationButton);
        Controls.Add(page);

        _showPassword.CheckedChanged += (_, _) =>
        {
            PasswordInput.UseSystemPasswordChar = !_showPassword.Checked;
            ConfirmInput.UseSystemPasswordChar = !_showPassword.Checked;
        };

        _clock.Tick += (_, _) => ClockTick?.Invoke(this, EventArgs.Empty);
        VisibleChanged += (_, _) =>
        {
            if (Visible)
                _clock.Start();
            else
            {
                _clock.Stop();
                ClearForm();
            }
        };
        Disposed += (_, _) => _clock.Dispose();
    }

    internal (TextBox Field, string Message)? GetPasswordError()
    {
        string password = PasswordInput.Text;
        if (password.Length is < 8 or > 64 || string.IsNullOrWhiteSpace(password))
            return (PasswordInput, "Mật khẩu cần 8–64 ký tự và không được chỉ gồm khoảng trắng.");

        if (!string.Equals(password, ConfirmInput.Text, StringComparison.Ordinal))
            return (ConfirmInput, "Mật khẩu xác nhận không khớp.");

        return null;
    }

    internal void ClearForm()
    {
        PasswordInput.Clear();
        ConfirmInput.Clear();
        _showPassword.Checked = false;
        ExpiryLabel.Text = "";
    }
}
