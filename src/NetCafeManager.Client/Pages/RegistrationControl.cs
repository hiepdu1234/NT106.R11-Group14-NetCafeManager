using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class RegistrationControl : UserControl
{
    internal TextBox FullNameInput { get; } = NewTextBox("Họ tên (giả lập)");
    internal TextBox UsernameInput { get; } = NewTextBox("Tên đăng nhập (giả lập)");
    internal TextBox EmailInput { get; } = NewTextBox("Email thử nghiệm");
    internal TextBox PasswordInput { get; } = NewTextBox("Mật khẩu thử nghiệm", true);
    internal TextBox ConfirmInput { get; } = NewTextBox("Xác nhận mật khẩu", true);
    internal Button ContinueButton { get; } = NewButton("Tiếp tục (Demo)", true);
    internal Button BackButton { get; } = NewButton("Quay lại đăng nhập");
    private readonly CheckBox _show = NewCheckBox("Hiện mật khẩu");
    public event EventHandler? ContinueRequested;
    public event EventHandler? BackRequested;

    public RegistrationControl()
    {
        Dock = DockStyle.Fill;
        FullNameInput.MaxLength = 150;
        UsernameInput.MaxLength = 64;
        EmailInput.MaxLength = 254;
        PasswordInput.MaxLength = ConfirmInput.MaxLength = 64;
        var page = NewPage("ĐĂNG KÝ – DEMO", "Chỉ mô phỏng giao diện. Không tạo tài khoản, không gửi email. Hãy nhập dữ liệu giả.");
        AddField(page, "Họ tên", FullNameInput);
        AddField(page, "Tên đăng nhập", UsernameInput);
        AddField(page, "Email", EmailInput);
        AddField(page, "Mật khẩu", PasswordInput);
        AddField(page, "Xác nhận mật khẩu", ConfirmInput);
        AddItem(page, _show);
        AddItem(page, ContinueButton);
        AddItem(page, BackButton);
        Controls.Add(page);
        _show.CheckedChanged += (_, _) => PasswordInput.UseSystemPasswordChar = ConfirmInput.UseSystemPasswordChar = !_show.Checked;
        ContinueButton.Click += (_, _) => ContinueRequested?.Invoke(this, EventArgs.Empty);
        BackButton.Click += (_, _) => BackRequested?.Invoke(this, EventArgs.Empty);
    }

    internal void ClearPasswords()
    {
        PasswordInput.Clear();
        ConfirmInput.Clear();
        _show.Checked = false;
    }

    internal void ClearForm()
    {
        FullNameInput.Clear();
        UsernameInput.Clear();
        EmailInput.Clear();
        ClearPasswords();
    }
}
