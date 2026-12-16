using System.Net.Mail;
using NetCafeManager.Client.Pages;
using NetCafeManager.Shared.Authentication;
namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    private RegistrationControl RegistrationPage => _view.RegistrationPage;
    private RegistrationOtpControl RegistrationOtpPage => _view.RegistrationOtpPage;

    private RegistrationPasswordControl RegistrationPasswordPage => _view.RegistrationPasswordPage;
    private bool _registrationActive;

    private int _registrationVersion;
    private RegistrationResponse? _pendingRegistrationOtp;

    private bool _registrationNeedsNewOtp;

    private bool _registrationCompleting;
    internal bool CanOpenRegistration => CanOpenLogin && !_authenticated && !_remoteLocked && !_isClosing;

    internal bool CanOpenRegistrationPassword => RegistrationPasswordSecondsLeft() > 0;

    private long RegistrationPasswordSecondsLeft()
    {
        var pending = _pendingRegistrationOtp;
        if (!CanOpenRegistration || !_registrationActive || _registrationNeedsNewOtp ||
            pending?.RegistrationId is not Guid id || id == Guid.Empty ||
            pending.VerificationToken is not { Length: 64 } ||
            pending.ExpiresAtUtc is not DateTimeOffset expires)
            return 0;

        return Math.Max(0L, (long)Math.Ceiling(
            (expires - DateTimeOffset.UtcNow).TotalSeconds));
    }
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
          id == _pendingRegistrationOtp?.RegistrationId ||
          response.ExpiresAtUtc is not DateTimeOffset expires ||
          response.ResendAvailableAtUtc is not DateTimeOffset resend ||
          resend > expires)
        {
            if (_pendingRegistrationOtp is not null)
                _registrationNeedsNewOtp = true;

            SetStatus(
                "Phản hồi OTP thiếu dữ liệu hoặc mốc thời gian không hợp lệ.",
                error: true);

            return;
        }
        _pendingRegistrationOtp = response with
        {
            VerificationToken = null
        };

        _registrationNeedsNewOtp = false;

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

    private void ShowUnconfirmedRegistration()
    {
        _loginPage.RegistrationNotice.Visible = true;
        ShowPage("login");
        SetStatus("Chưa rõ kết quả. Hãy thử đăng nhập trước khi đăng ký lại.",
            error: true);
    }

    private async Task ApplyRegistrationResultAsync(RegistrationResponse? result, Guid id)
    {
        if (result is null ||
            (result.RegistrationId is Guid other && other != id) ||
            result.VerificationToken is not null ||
            (result.IsSuccess && !string.IsNullOrEmpty(result.ErrorCode)))
        {
            ShowUnconfirmedRegistration();
            return;
        }

        if (result.IsSuccess)
        {
            _loginPage.RegistrationNotice.Visible = false;
            _loginPage.PasswordInput.Clear();
            ShowPage("login");
            SetStatus("Đăng ký thành công. Hãy đăng nhập.", success: true);
            return;
        }

        var page = RegistrationPasswordPage;
        switch (result.ErrorCode)
        {
            case "REGISTRATION_INVALID_PASSWORD":
                RegistrationError(page.PasswordInput, "Mật khẩu phải có 8–64 ký tự.");
                break;
            case "REGISTRATION_PASSWORD_MISMATCH":
                RegistrationError(page.ConfirmInput, "Mật khẩu xác nhận không khớp.");
                break;
            case "REGISTRATION_RATE_LIMITED":
                SetStatus("Quá nhiều yêu cầu. Hãy đợi và thử lại nếu còn hạn.", error: true);
                break;
            case "REGISTRATION_INVALID_VERIFICATION":
                ClearPendingRegistrationOtp();
                ShowPage("registration");
                SetStatus("Xác minh không còn hợp lệ. Hãy yêu cầu OTP mới.", error: true);
                break;
            case "REGISTRATION_MACHINE_REQUIRED":
            case "MACHINE_NOT_VERIFIED":
                if (_client is { } current && await ResetConnectionAsync(current) &&
                    !_isClosing && !_view.IsDisposed && !_view.Disposing && _client is null)
                {
                    ShowPage("machine");
                    SetStatus("Hãy xác thực máy lại trước khi đăng ký.", error: true);
                }
                break;
            case "REGISTRATION_SESSION_ACTIVE":
                ShowPage("login");
                SetStatus("Server báo máy còn phiên hoạt động. Hãy kiểm tra phiên.", error: true);
                break;
            case "E001":
            case "INVALID_MESSAGE_TYPE":
                ShowPage("login");
                SetStatus("Server chưa hỗ trợ lệnh hoàn tất đăng ký.", error: true);
                break;
            case "REGISTRATION_INVALID_REQUEST":
                ShowPage("login");
                SetStatus("Yêu cầu đăng ký không hợp lệ. Kiểm tra phiên bản Client và Server.", error: true);
                break;
            default:
                ShowUnconfirmedRegistration();
                break;
        }
    }
    internal bool RefreshRegistrationPasswordUi()
    {
        if (_isClosing || _view.IsDisposed || _view.Disposing ||
            !RegistrationPasswordPage.Visible)
            return false;

        if (_registrationCompleting) return false;

        if (!_registrationActive || !CanOpenRegistration)
        {
            ShowPage("login");
            return false;
        }

        long seconds = RegistrationPasswordSecondsLeft();
        if (seconds == 0)
        {
            ClearPendingRegistrationOtp();
            ShowPage("registration");
            SetStatus("Hết hạn xác minh. Hãy yêu cầu mã OTP mới.", error: true);
            return false;
        }

        RegistrationPasswordPage.ExpiryLabel.Text =
            $"Còn {seconds / 60:00}:{seconds % 60:00} để hoàn tất đăng ký.";
        return true;
    }

    internal async Task CompleteRegistrationAsync()
    {
        var source = _client;
        if (source is null || _registrationCompleting ||
            !RefreshRegistrationPasswordUi())
            return;

        var pending = _pendingRegistrationOtp;
        if (pending?.RegistrationId is not Guid id || id == Guid.Empty ||
            pending.VerificationToken is not string token ||
            token.Length != 64 || !token.All(char.IsAsciiHexDigit))
        {
            ClearPendingRegistrationOtp();
            ShowPage("registration");
            SetStatus("Hãy yêu cầu OTP và xác minh lại.", error: true);
            return;
        }

        var page = RegistrationPasswordPage;
        if (page.GetPasswordError() is { } error)
        {
            RegistrationError(error.Field, error.Message);
            return;
        }

        int version = _registrationVersion;
        bool IsStale() =>
            _isClosing || _view.IsDisposed || _view.Disposing ||
            !_registrationActive || version != _registrationVersion ||
            !ReferenceEquals(_client, source) ||
            !ReferenceEquals(_pendingRegistrationOtp, pending);

        RegistrationResponse result;
        _registrationCompleting = true;
        page.Enabled = false;
        page.ExpiryLabel.Text = "Đang chờ Server xác nhận...";
        SetStatus("Đang hoàn tất đăng ký...");

        try
        {
            result = await source.SendAsync<
                CompleteRegistrationRequest, RegistrationResponse>(
                RegistrationMessageTypes.Complete,
                new CompleteRegistrationRequest(
                    id, token, page.PasswordInput.Text, page.ConfirmInput.Text),
                _applicationLifetime.Token);
        }
        catch (Exception) when (IsStale())
        {
            return;
        }
        catch (TimeoutException) when (CanOpenRegistration)
        {
            // TcpClientAgent chưa lấy được khóa gửi, chưa ghi request.
            SetStatus("Chưa gửi được yêu cầu. Hãy thử lại nếu còn hạn.", error: true);
            return;
        }
        catch (Exception ex)
        {
            ShowUnconfirmedRegistration();
            if (ex is System.IO.IOException or System.IO.InvalidDataException
                or System.Net.Sockets.SocketException or System.Text.Json.JsonException
                or OperationCanceledException or ObjectDisposedException or TimeoutException)
            {
                await HandleNetworkFailureAsync();
            }
            return;
        }
        finally
        {
            if (!IsStale())
            {
                _registrationCompleting = false;
                page.Enabled = true;
            }
        }

        if (IsStale()) return;
        if (!CanOpenRegistration)
        {
            ShowUnconfirmedRegistration();
            return;
        }

        await ApplyRegistrationResultAsync(result, id);
    }
    internal void RefreshRegistrationOtpUi()
    {
        if (_view.IsDisposed || _view.Disposing) return;

        if (_registrationCompleting) return;

        var page = RegistrationOtpPage;
        var pending = _pendingRegistrationOtp;

        if (pending?.RegistrationId is not Guid id ||
            id == Guid.Empty ||
            pending.ExpiresAtUtc is not DateTimeOffset expires ||
            pending.ResendAvailableAtUtc is not DateTimeOffset resend)
        {
            page.VerifyButton.Enabled = false;
            page.ResendButton.Enabled = false;
            page.OtpInput.ReadOnly = true;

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
        if (remaining == 0 && pending.VerificationToken is not null)
        {
            pending = pending with
            {
                VerificationToken = null
            };

            _pendingRegistrationOtp = pending;
            _registrationNeedsNewOtp = true;

            SetStatus(
                "Hết hạn xác minh. Hãy yêu cầu OTP mới.",
                error: true);
        }

        bool verified = pending.VerificationToken is not null;

        bool ready = CanOpenRegistration &&
                     _registrationActive &&
                     !_busy &&
                     !verified;

        bool canVerify = ready &&
                         remaining > 0 &&
                         !_registrationNeedsNewOtp;

        page.VerifyButton.Enabled = canVerify;

        page.ResendButton.Enabled = ready && wait == 0;

        page.OtpInput.ReadOnly = !canVerify;

        page.AttemptLabel.Text = _registrationNeedsNewOtp
            ? "Hãy yêu cầu mã mới khi hết thời gian chờ."
            : "";
        if (verified)
        {
            page.EmailLabel.Text = "Email đã được xác minh.";

            page.ExpiryLabel.Text =
                $"Còn {remaining / 60:00}:{remaining % 60:00} để hoàn tất đăng ký.";

            page.ResendCountdownLabel.Text = "";

            return;
        }

        page.EmailLabel.Text =
            "Hãy kiểm tra hộp thư và thư rác.";
        page.ExpiryLabel.Text = remaining > 0
            ? $"Mã còn hạn {remaining / 60:00}:{remaining % 60:00}"
            : "Đã đến thời điểm hết hạn của mã.";

        page.ResendCountdownLabel.Text = wait > 0
            ? $"Có thể gửi lại sau {wait} giây."
            : "Đã hết thời gian chờ gửi lại.";
    }

    internal async Task ResendRegistrationOtpAsync()
    {
        var pending = _pendingRegistrationOtp;

        if (!CanOpenRegistration ||
            !_registrationActive ||
            pending?.RegistrationId is not Guid id ||
            id == Guid.Empty ||
            pending.ResendAvailableAtUtc is not DateTimeOffset resend ||
            pending.VerificationToken is not null)
            return;

        if (DateTimeOffset.UtcNow < resend)
        {
            SetStatus(
                "Chưa đến thời điểm gửi lại OTP.",
                error: true);

            return;
        }

        RegistrationOtpPage.OtpInput.Clear();

        await ContinueRegistrationAsync();
    }

    internal async Task VerifyRegistrationOtpAsync()
    {
        // Bước 6.2 - Kiểm tra trạng thái đăng ký
        var source = _client;
        var pending = _pendingRegistrationOtp;

        if (source is null ||
            !CanOpenRegistration ||
            !_registrationActive ||
            pending?.RegistrationId is not Guid id ||
            id == Guid.Empty ||
            pending.ExpiresAtUtc is not DateTimeOffset expires ||
            pending.VerificationToken is not null ||
            _registrationNeedsNewOtp)
            return;

        // Bước 6.3 - Kiểm tra thời hạn OTP
        if (DateTimeOffset.UtcNow >= expires)
        {
            SetStatus(
                "Mã đã hết hạn. Hãy yêu cầu mã mới.",
                error: true);

            return;
        }

        // Bước 6.4 - Kiểm tra định dạng OTP
        var input = RegistrationOtpPage.OtpInput;
        string otp = input.Text;

        if (otp.Length != 6 || !otp.All(char.IsAsciiDigit))
        {
            RegistrationError(
                input,
                "Nhập đúng 6 chữ số từ 0 đến 9.");

            input.SelectAll();
            return;
        }

        // Bước 6.5 - Kiểm tra phản hồi cũ
        int version = _registrationVersion;

        bool IsStale() =>
            _isClosing ||
            _view.IsDisposed ||
            _view.Disposing ||
            !_registrationActive ||
            version != _registrationVersion ||
            !ReferenceEquals(_client, source) ||
            !ReferenceEquals(_pendingRegistrationOtp, pending);

        input.Clear();

        SetStatus("Đang xác minh OTP...");

        // Bước 6.6 - Gửi OTP đến Server
        RegistrationResponse result;

        try
        {
            result = await source.SendAsync<
                VerifyRegistrationOtpRequest,
                RegistrationResponse>(
                    RegistrationMessageTypes.VerifyOtp,
                    new VerifyRegistrationOtpRequest(id, otp),
                    _applicationLifetime.Token);
        }
        catch (Exception) when (IsStale())
        {
            return;
        }
        catch (Exception ex) when (
            ex is System.IO.IOException
            or OperationCanceledException
            or System.Net.Sockets.SocketException
            or System.IO.InvalidDataException
            or System.Text.Json.JsonException)
        {
            _registrationNeedsNewOtp = true;
            throw;
        }

        if (IsStale() || !CanOpenRegistration)
            return;

        // Bước 6.7 - Xử lý xác minh thất bại
        if (!result.IsSuccess)
        {
            RegistrationError(
                input,
                result.ErrorCode == "REGISTRATION_INVALID_VERIFICATION"
                    ? "Mã không hợp lệ hoặc đã hết hạn. Vui lòng thử lại."
                    : "Chưa thể xác minh mã. Vui lòng thử lại sau.");

            return;
        }

        // Bước 7.1 - Kiểm tra VerificationToken
        string? token = result.VerificationToken;
        var now = DateTimeOffset.UtcNow;

        if (result.RegistrationId != id ||
            token is not { Length: 64 } ||
            !token.All(char.IsAsciiHexDigit) ||
            result.ExpiresAtUtc is not DateTimeOffset deadline ||
            deadline <= now ||
            expires <= now)
        {
            _registrationNeedsNewOtp = true;

            SetStatus(
                "Không thể tiếp tục xác minh. Hãy yêu cầu mã mới.",
                error: true);

            return;
        }

        // Bước 7.2 - Lưu token trong bộ nhớ
        _pendingRegistrationOtp = pending with
        {
            VerificationToken = token,
            ExpiresAtUtc = deadline < expires ? deadline : expires
        };

        ShowPage("registration-password");
        if (RefreshRegistrationPasswordUi())
            SetStatus("Email đã được xác minh. Hãy tạo mật khẩu.", success: true);
    }

    internal void BackToRegistration()
    {
        if (!CanOpenRegistration || !_registrationActive || _busy) return;
        ClearPendingRegistrationOtp();
        ShowPage("registration");
        SetStatus("Kiểm tra lại thông tin đăng ký.");
    }

    private void ClearPendingRegistrationOtp()
    {
        _registrationVersion++;
        if (_registrationCompleting && !_isClosing)
            _loginPage.RegistrationNotice.Visible = true;

        _registrationCompleting = false;
        RegistrationPasswordPage.Enabled = true;
        _pendingRegistrationOtp = null;
        _registrationNeedsNewOtp = false;
        RegistrationPasswordPage.ClearForm();
        RegistrationOtpPage.OtpInput.Clear();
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
