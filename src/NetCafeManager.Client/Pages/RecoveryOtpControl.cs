using System;
using System.Drawing;
using System.Windows.Forms;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class RecoveryOtpControl : UserControl
{
    internal TextBox OtpInput { get; } = NewTextBox("Mã OTP gồm 6 chữ số");
    internal Button VerifyOtpButton { get; } = NewButton("Xác minh OTP", isPrimary: true);
    internal Button PreviewResetButton { get; } = NewButton("Xem trước giao diện đặt mật khẩu mới");
    internal Button BackButton { get; } = NewButton("Quay lại");
    public event EventHandler? VerifyOtpRequested;
    public event EventHandler? PreviewResetRequested;
    public event EventHandler? BackRequested;

    public RecoveryOtpControl()
    {
        Dock = DockStyle.Fill;
        OtpInput.MaxLength = 6;
        TableLayoutPanel page = NewPage("NHẬP MÃ OTP", "Mã xác nhận gồm đúng 6 chữ số.");
        AddItem(page, Hint("Hãy yêu cầu OTP từ màn hình trước và kiểm tra email đăng ký."));
        AddField(page, "Mã OTP", OtpInput);
        AddItem(page, VerifyOtpButton);
        AddItem(page, PreviewResetButton);
        AddItem(page, BackButton);
        Controls.Add(page);
        VerifyOtpButton.Click += (_, _) => VerifyOtpRequested?.Invoke(this, EventArgs.Empty);
        PreviewResetButton.Click += (_, _) => PreviewResetRequested?.Invoke(this, EventArgs.Empty);
        BackButton.Click += (_, _) => BackRequested?.Invoke(this, EventArgs.Empty);
    }
}
