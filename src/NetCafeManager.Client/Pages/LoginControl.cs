
using System;
using System.Windows.Forms;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class LoginControl : UserControl
{
    internal TextBox UsernameInput { get; } =
        NewTextBox("Tên đăng nhập");

    internal TextBox PasswordInput { get; } =
        NewTextBox("Mật khẩu", isPassword: true);

    internal Button LoginButton { get; } =
        NewButton("Đăng nhập", isPrimary: true);

    internal Button MachineSetupButton { get; } =
        NewButton("Thiết lập / xác thực thiết bị");

    internal Button ForgotPasswordButton { get; } =
        NewButton("Quên mật khẩu?");

    internal Button RegistrationButton { get; } = NewButton("Đăng ký tài khoản");

    internal Label RegistrationNotice { get; } = Hint(
    "Chưa xác nhận được kết quả đăng ký. Hãy thử đăng nhập trước khi đăng ký lại.");
    public event EventHandler? RegistrationRequested;

    private readonly CheckBox _showPassword =
        NewCheckBox("Hiện mật khẩu");

    public event EventHandler? LoginRequested;
    public event EventHandler? MachineSetupRequested;
    public event EventHandler? ForgotPasswordRequested;

    public LoginControl()
    {
        Dock = DockStyle.Fill;

        PasswordInput.MaxLength = 64;

        BuildLayout();
        BindEvents();
    }

    private void BuildLayout()
    {
        TableLayoutPanel page = NewPage(
            "ĐĂNG NHẬP",
            "Server sẽ xác định vai trò và mở giao diện phù hợp.");

        AddItem(page, MachineSetupButton);

        AddItem(page, Hint(
            "Thiết bị phải được xác thực trước khi đăng nhập."));
        RegistrationNotice.Visible = false;
        RegistrationNotice.ForeColor = Theme.Error;
        AddItem(page, RegistrationNotice);

        AddField(page, "Tên đăng nhập", UsernameInput);

        AddField(page, "Mật khẩu", PasswordInput);

        AddItem(page, _showPassword);

        AddItem(page, LoginButton);

        AddItem(page, ForgotPasswordButton);
        AddItem(page, RegistrationButton);

        Controls.Add(page);
    }

    private void BindEvents()
    {
        _showPassword.CheckedChanged += (_, _) =>
        {
            PasswordInput.UseSystemPasswordChar =
                !_showPassword.Checked;
        };

        LoginButton.Click += (_, _) =>
        {
            LoginRequested?.Invoke(this, EventArgs.Empty);
        };

        MachineSetupButton.Click += (_, _) =>
        {
            MachineSetupRequested?.Invoke(this, EventArgs.Empty);
        };

        RegistrationButton.Click += (_, _) => RegistrationRequested?.Invoke(this, EventArgs.Empty);

        ForgotPasswordButton.Click += (_, _) =>
        {
            ForgotPasswordRequested?.Invoke(this, EventArgs.Empty);
        };
    }

    public void ClearPassword()
    {
        PasswordInput.Clear();
    }
}
