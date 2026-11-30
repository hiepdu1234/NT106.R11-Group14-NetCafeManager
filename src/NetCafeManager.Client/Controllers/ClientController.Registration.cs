using System.Net.Mail;
using NetCafeManager.Client.Pages;

namespace NetCafeManager.Client.Controllers;

// Demo-only state. Never sends credentials, OTP or registration requests to Server.
internal sealed partial class ClientController
{
    private RegistrationControl RegistrationPage => _view.RegistrationPage;
    private RegistrationOtpControl RegistrationOtpPage => _view.RegistrationOtpPage;
    private DateTimeOffset? _demoOtpExpires;
    private DateTimeOffset? _demoResendAvailableAt;
    private int _demoAttempts;
    private static readonly TimeSpan DemoOtpLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DemoResendDelay = TimeSpan.FromSeconds(30);
    private bool _demoRegistrationActive;
    internal bool CanOpenRegistration => CanOpenLogin && !_authenticated && !_remoteLocked && !_isClosing;

    internal void BeginRegistration()
    {
        if (!CanOpenRegistration || _busy) return;
        ResetRegistration();
        _demoRegistrationActive = true;
        ShowPage("registration");
        SetStatus("Chế độ Demo: chỉ nhập dữ liệu giả.");
    }

    internal void ContinueRegistration()
    {
        if (!CanOpenRegistration || !_demoRegistrationActive || _busy) return;
        var page = RegistrationPage;
        _errors.Clear();
        if (!Require(page.FullNameInput, "Vui lòng nhập họ tên thử nghiệm.") ||
            !Require(page.UsernameInput, "Vui lòng nhập tên đăng nhập.") ||
            !Require(page.EmailInput, "Vui lòng nhập email thử nghiệm.") ||
            !Require(page.PasswordInput, "Vui lòng nhập mật khẩu thử nghiệm.") ||
            !Require(page.ConfirmInput, "Vui lòng xác nhận mật khẩu.")) return;
        if (page.UsernameInput.Text.Any(char.IsWhiteSpace))
        {
            RegistrationError(page.UsernameInput, "Tên đăng nhập không được chứa khoảng trắng."); return;
        }
        string email = page.EmailInput.Text.Trim();
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email)
        {
            RegistrationError(page.EmailInput, "Email không đúng định dạng."); return;
        }
        if (page.PasswordInput.Text.Length is < 8 or > 64)
        {
            RegistrationError(page.PasswordInput, "Mật khẩu phải có từ 8 đến 64 ký tự."); return;
        }
        if (page.PasswordInput.Text != page.ConfirmInput.Text)
        {
            RegistrationError(page.ConfirmInput, "Hai mật khẩu không giống nhau."); return;
        }
        int at = email.LastIndexOf('@');
        RegistrationOtpPage.EmailLabel.Text = "Email mô phỏng: " + email[..1] + "***" + email[at..];
        page.ClearPasswords();
        IssueDemoOtp();
        ShowPage("registration-otp");
        SetStatus("Đã tạo OTP mô phỏng. Không gửi email thật.");
    }

    private void RegistrationError(TextBox field, string message)
    {
        _errors.SetError(field, message);
        SetStatus(message, error: true);
        field.Focus();
    }

    private void IssueDemoOtp()
    {
        var now = DateTimeOffset.UtcNow;
        _demoOtpExpires = now + DemoOtpLifetime;
        _demoResendAvailableAt = now + DemoResendDelay;
        _demoAttempts = 3;
        RegistrationOtpPage.OtpInput.Clear();
        RefreshRegistrationOtpUi();
    }

    internal void RefreshRegistrationOtpUi()
    {
        if (_view.IsDisposed || _view.Disposing) return;
        var page = RegistrationOtpPage;
        var now = DateTimeOffset.UtcNow;
        bool issued = _demoRegistrationActive && _demoOtpExpires.HasValue && _demoResendAvailableAt.HasValue;
        int remaining = issued ? (int)Math.Max(0, Math.Ceiling((_demoOtpExpires!.Value - now).TotalSeconds)) : 0;
        int cooldown = issued ? (int)Math.Max(0, Math.Ceiling((_demoResendAvailableAt!.Value - now).TotalSeconds)) : 0;
        bool canAct = issued && CanOpenRegistration && !_busy;
        page.AttemptLabel.Text = issued ? $"Số lần thử còn lại: {_demoAttempts}" : "";
        page.ExpiryLabel.Text = !issued ? "" : remaining > 0
            ? $"Mã hết hạn sau {remaining / 60:00}:{remaining % 60:00}" : "Mã mô phỏng đã hết hạn.";
        page.ResendCountdownLabel.Text = !issued ? "" : cooldown > 0
            ? $"Có thể gửi lại sau {cooldown} giây." : "Có thể gửi lại mã mô phỏng.";
        page.VerifyButton.Enabled = canAct && remaining > 0 && _demoAttempts > 0;
        page.ResendButton.Enabled = canAct && cooldown == 0;
    }

    internal void ResendRegistrationOtp()
    {
        if (!CanOpenRegistration || !_demoRegistrationActive || _busy || _demoOtpExpires is null) return;
        if (_demoResendAvailableAt is null || DateTimeOffset.UtcNow < _demoResendAvailableAt.Value)
        {
            RefreshRegistrationOtpUi();
            SetStatus("Chưa hết thời gian chờ gửi lại mã mô phỏng.", error: true);
            return;
        }
        _errors.Clear();
        IssueDemoOtp();
        SetStatus("Đã gửi lại mã mô phỏng (123456). Không có email thật.");
    }

    internal void VerifyRegistrationOtp()
    {
        if (!CanOpenRegistration || !_demoRegistrationActive || _busy || _demoOtpExpires is null) return;
        var input = RegistrationOtpPage.OtpInput;
        if (_demoOtpExpires.Value <= DateTimeOffset.UtcNow || _demoAttempts <= 0)
        {
            RegistrationError(input, "Mã mô phỏng hết hạn hoặc hết lượt thử. Hãy gửi lại."); return;
        }
        string otp = input.Text.Trim();
        if (otp.Length != 6 || !otp.All(c => c >= '0' && c <= '9'))
        {
            RegistrationError(input, "OTP phải gồm đúng 6 chữ số."); return;
        }
        if (otp != "123456")
        {
            _demoAttempts--;
            RefreshRegistrationOtpUi();
            RegistrationError(input, "Mã OTP mô phỏng không đúng."); return;
        }
        ResetRegistration();
        ShowPage("login");
        SetStatus("Hoàn tất đăng ký mô phỏng. Không có tài khoản thật được tạo.", success: true);
    }

    internal void BackToRegistration()
    {
        if (!CanOpenRegistration || !_demoRegistrationActive || _busy) return;
        _demoOtpExpires = null;
        _demoResendAvailableAt = null;
        _demoAttempts = 0;
        RegistrationOtpPage.OtpInput.Clear();
        ShowPage("registration");
        SetStatus("Nhập lại mật khẩu thử nghiệm để tiếp tục.");
    }

    internal void ResetRegistration()
    {
        _demoRegistrationActive = false;
        _demoOtpExpires = null;
        _demoResendAvailableAt = null;
        _demoAttempts = 0;
        RegistrationPage.ClearForm();
        RegistrationOtpPage.OtpInput.Clear();
        RegistrationOtpPage.EmailLabel.Text = "";
        RefreshRegistrationOtpUi();
    }
}
