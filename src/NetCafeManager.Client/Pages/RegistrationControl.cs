using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class RegistrationControl : UserControl
{
    internal TextBox FullNameInput { get; } = NewTextBox("Họ và tên");
    internal TextBox UsernameInput { get; } = NewTextBox("Tên đăng nhập");
    internal TextBox EmailInput { get; } = NewTextBox("Email");
    internal Button ContinueButton { get; } = NewButton("Gửi OTP", true);
    internal Button BackButton { get; } = NewButton("Quay lại đăng nhập");
    public event EventHandler? ContinueRequested;
    public event EventHandler? BackRequested;

    public RegistrationControl()
    {
        Dock = DockStyle.Fill;
        FullNameInput.MaxLength = 100;
        UsernameInput.MaxLength = 50;
        EmailInput.MaxLength = 255;
        var page = NewPage(
            "ĐĂNG KÝ TÀI KHOẢN",
            "Bước 1/3 - Nhập thông tin tài khoản để xác minh email.");
        AddField(page, "Họ tên", FullNameInput);
        AddField(page, "Tên đăng nhập", UsernameInput);
        AddField(page, "Email", EmailInput);
        AddItem(page, ContinueButton);
        AddItem(page, BackButton);
        Controls.Add(page);
        ContinueButton.Click += (_, _) => ContinueRequested?.Invoke(this, EventArgs.Empty);
        BackButton.Click += (_, _) => BackRequested?.Invoke(this, EventArgs.Empty);
    }


    internal void ClearForm()
    {
        FullNameInput.Clear();
        UsernameInput.Clear();
        EmailInput.Clear();
    }
}
