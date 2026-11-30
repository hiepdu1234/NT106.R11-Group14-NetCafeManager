using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class RegistrationOtpControl : UserControl
{
    internal Label EmailLabel { get; } = Hint("");
    internal Label AttemptLabel { get; } = Hint("");
    internal Label ExpiryLabel { get; } = Hint("");
    internal Label ResendCountdownLabel { get; } = Hint("");
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 250 };
    public event EventHandler? ClockTick;
    internal TextBox OtpInput { get; } = NewTextBox("6 chữ số thử nghiệm");
    internal Button VerifyButton { get; } = NewButton("Xác minh (Demo)", true);
    internal Button ResendButton { get; } = NewButton("Gửi lại mã mô phỏng");
    internal Button BackButton { get; } = NewButton("Quay lại đăng ký");
    public event EventHandler? VerifyRequested;
    public event EventHandler? ResendRequested;
    public event EventHandler? BackRequested;

    public RegistrationOtpControl()
    {
        Dock = DockStyle.Fill;
        OtpInput.MaxLength = 6;
        var page = NewPage("XÁC MINH ĐĂNG KÝ – DEMO", "Không có email thật. Mã thử nghiệm là 123456; hết hạn sau 2 phút.");
        AddItem(page, EmailLabel);
        AddItem(page, AttemptLabel);
        AddItem(page, ExpiryLabel);
        AddItem(page, ResendCountdownLabel);
        AddField(page, "Mã OTP", OtpInput);
        AddItem(page, VerifyButton);
        AddItem(page, ResendButton);
        AddItem(page, BackButton);
        Controls.Add(page);
        VerifyButton.Click += (_, _) => VerifyRequested?.Invoke(this, EventArgs.Empty);
        ResendButton.Click += (_, _) => ResendRequested?.Invoke(this, EventArgs.Empty);
        BackButton.Click += (_, _) => BackRequested?.Invoke(this, EventArgs.Empty);
        _clock.Tick += (_, _) => ClockTick?.Invoke(this, EventArgs.Empty);
        VisibleChanged += (_, _) => { if (Visible) _clock.Start(); else _clock.Stop(); };
        Disposed += (_, _) => _clock.Dispose();
    }
}
