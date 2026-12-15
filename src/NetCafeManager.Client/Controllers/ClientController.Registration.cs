using System.Net.Mail;
using NetCafeManager.Client.Pages;
using NetCafeManager.Shared.Authentication;
namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    private RegistrationControl RegistrationPage => _view.RegistrationPage;
    private RegistrationOtpControl RegistrationOtpPage => _view.RegistrationOtpPage;
    private bool _registrationActive;

    private int _registrationVersion;
    private RegistrationResponse? _pendingRegistrationOtp;
    internal bool CanOpenRegistration => CanOpenLogin && !_authenticated && !_remoteLocked && !_isClosing;

    internal void BeginRegistration()
    {
        if (!CanOpenRegistration || _busy) return;
        ResetRegistration();
        _registrationActive = true;
        ShowPage("registration");
        SetStatus("Nhập họ tên, tên đăng nhập và email để đăng ký.");
    }

    internal async Task ContinueRegistrationAsync()
    {
        var source = _client;

        if (source is null ||
            !CanOpenRegistration ||
            !_registrationActive)
            return;
        var page = RegistrationPage;
        _errors.Clear();
        var request = new RequestRegistrationOtpRequest(
           page.FullNameInput.Text.Trim(),
           page.UsernameInput.Text.Trim(),
           page.EmailInput.Text.Trim());

        if (request.FullName.Length is < 1 or > 100 ||
            request.FullName.Any(char.IsControl))
        {
            RegistrationError(page.FullNameInput,
                "Họ tên phải có từ 1 đến 100 ký tự.");
            return;
        }

        if (request.Username.Length is < 3 or > 50 ||
            request.Username.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            RegistrationError(page.UsernameInput,
                "Tên đăng nhập phải có từ 3 đến 50 ký tự và không chứa khoảng trắng.");
            return;
        }

        string email = request.Email;

        if (email.Length is < 3 or > 255 ||
            email.Any(char.IsControl) ||
            !MailAddress.TryCreate(email, out var address) ||
            !string.Equals(address.Address, email, StringComparison.OrdinalIgnoreCase))
        {
            RegistrationError(page.EmailInput,
                "Email không đúng định dạng.");
            return;
        }

        int version = _registrationVersion;

        bool IsStale() =>
            _isClosing || _view.IsDisposed || _view.Disposing ||
            !_registrationActive || version != _registrationVersion ||
            !ReferenceEquals(_client, source);

        SetStatus("Đang yêu cầu mã xác minh...");

        RegistrationResponse response;

        page.Enabled = false;

        try
        {
            response = await source.SendAsync<
                RequestRegistrationOtpRequest,
                RegistrationResponse>(
                    RegistrationMessageTypes.RequestOtp,
                    request,
                    _applicationLifetime.Token);
        }
        catch (Exception) when (IsStale())
        {
            return;
        }
        finally
        {
            if (!page.IsDisposed && !page.Disposing)
                page.Enabled = true;
        }

        if (IsStale() || !CanOpenRegistration)
            return;
        if (!response.IsSuccess)
        {
            SetStatus(
                response.ErrorCode == "REGISTRATION_INVALID_INPUT"
                    ? "Kiểm tra lại họ tên, tên đăng nhập và email."
                    : "Chưa thể yêu cầu mã xác minh. Vui lòng thử lại sau.",
                error: true);

            return;
        }
        if (response.RegistrationId is not Guid id ||
            id == Guid.Empty ||
            response.ExpiresAtUtc is not DateTimeOffset expires ||
            response.ResendAvailableAtUtc is not DateTimeOffset resend ||
            resend > expires)
        {
            SetStatus(
                "Phản hồi OTP thiếu dữ liệu hoặc mốc thời gian không hợp lệ.",
                error: true);

            return;
        }
        _pendingRegistrationOtp = response;

        RegistrationOtpPage.OtpInput.Clear();

        RegistrationOtpPage.EmailLabel.Text =
            "Hãy kiểm tra hộp thư và thư rác.";

        ShowPage("registration-otp");

        SetStatus(
            "Nếu thông tin hợp lệ, mã xác nhận sẽ được gửi tới email đăng ký.");
    }

    private void RegistrationError(TextBox field, string message)
    {
        _errors.SetError(field, message);
        SetStatus(message, error: true);
        field.Focus();
    }

    internal void RefreshRegistrationOtpUi()
    {
        if (_view.IsDisposed || _view.Disposing) return;

        RegistrationOtpPage.VerifyButton.Enabled = false;
        RegistrationOtpPage.ResendButton.Enabled = false;
        var page = RegistrationOtpPage;

        if (_pendingRegistrationOtp?.ExpiresAtUtc is not DateTimeOffset expires ||
            _pendingRegistrationOtp?.ResendAvailableAtUtc is not DateTimeOffset resend)
        {
            page.ExpiryLabel.Text = "";
            page.ResendCountdownLabel.Text = "";
            return;
        }
        var now = DateTimeOffset.UtcNow;

        long remaining = Math.Max(
            0L,
            (long)Math.Ceiling((expires - now).TotalSeconds));

        long wait = Math.Max(
            0L,
            (long)Math.Ceiling((resend - now).TotalSeconds));
        page.ExpiryLabel.Text = remaining > 0
            ? $"Mã còn hạn {remaining / 60:00}:{remaining % 60:00}"
            : "Đã đến thời điểm hết hạn của mã.";

        page.ResendCountdownLabel.Text = wait > 0
            ? $"Có thể gửi lại sau {wait} giây."
            : "Đã hết thời gian chờ gửi lại.";
    }

    internal void ResendRegistrationOtp()
    {
        SetStatus("Chưa có yêu cầu OTP để gửi lại.");
    }

    internal void VerifyRegistrationOtp()
    {
        SetStatus("Chưa có yêu cầu OTP để xác minh.");
    }

    internal void BackToRegistration()
    {
        if (!CanOpenRegistration || !_registrationActive || _busy) return;
        RegistrationOtpPage.OtpInput.Clear();
        ShowPage("registration");
        SetStatus("Kiểm tra lại thông tin đăng ký.");
    }

    private void ClearPendingRegistrationOtp()
    {
        _registrationVersion++;
        _pendingRegistrationOtp = null;

        ClearPendingRegistrationOtp();
        RegistrationOtpPage.EmailLabel.Text = "";
        RegistrationOtpPage.AttemptLabel.Text = "";

        RefreshRegistrationOtpUi();
    }
    internal void ResetRegistration()
    {
        _registrationActive = false;
        RegistrationPage.ClearForm();
        ClearPendingRegistrationOtp();
    }
}
