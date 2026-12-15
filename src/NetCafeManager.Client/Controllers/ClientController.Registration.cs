using System.Net.Mail;
using NetCafeManager.Client.Pages;
using NetCafeManager.Shared.Authentication;
namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    private RegistrationControl RegistrationPage => _view.RegistrationPage;
    private RegistrationOtpControl RegistrationOtpPage => _view.RegistrationOtpPage;
    private bool _registrationActive;
    internal bool CanOpenRegistration => CanOpenLogin && !_authenticated && !_remoteLocked && !_isClosing;

    internal void BeginRegistration()
    {
        if (!CanOpenRegistration || _busy) return;
        ResetRegistration();
        _registrationActive = true;
        ShowPage("registration");
        SetStatus("Nhập họ tên, tên đăng nhập và email để đăng ký.");
    }

    internal void ContinueRegistration()
    {
        if (!CanOpenRegistration || !_registrationActive || _busy) return;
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

        // Bước 1.3 sẽ gửi request qua Gateway.
        SetStatus("Thông tin hợp lệ. Chưa gửi yêu cầu OTP đến Server.");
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

    internal void ResetRegistration()
    {
        _registrationActive = false;
        RegistrationPage.ClearForm();
        RegistrationOtpPage.OtpInput.Clear();
        RegistrationOtpPage.EmailLabel.Text = "";
        RefreshRegistrationOtpUi();
    }
}
