using System.IO;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Authentication;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    private CancellationTokenSource? _registrationWait;
    private string? _registrationCommand;

    private void ShowRegistrationNotice(string command)
    {
        _loginPage.RegistrationNotice.Text = command switch
        {
            RegistrationMessageTypes.RequestOtp =>
                "Chưa nhận kết quả xin OTP. Khi đăng ký lại, hãy đợi hết thời gian gửi lại và xin mã mới.",
            RegistrationMessageTypes.VerifyOtp =>
                "Chưa nhận kết quả xác minh. Mã có thể đã dùng. Hãy xin OTP mới khi được phép.",
            _ => "Chưa rõ kết quả đăng ký. Hãy thử đăng nhập trước khi đăng ký lại."
        };
        _loginPage.RegistrationNotice.Visible = true;
    }

    private void UpdateRegistrationExitButtons()
    {
        if (_registrationWait is null || !_registrationActive || _isClosing)
            return;

        // ExecuteAsync khóa các nút gửi. Chỉ mở đường thoát trên mỗi trang.
        RegistrationPage.BackButton.Enabled = true;
        RegistrationOtpPage.BackButton.Enabled = true;
        RegistrationPasswordPage.CancelRegistrationButton.Enabled = true;
    }

    private void SetRegistrationInputsLocked(bool locked)
    {
        if (_view.IsDisposed || _view.Disposing) return;
        RegistrationPage.FullNameInput.ReadOnly = locked;
        RegistrationPage.UsernameInput.ReadOnly = locked;
        RegistrationPage.EmailInput.ReadOnly = locked;
        RegistrationPasswordPage.PasswordInput.ReadOnly = locked;
        RegistrationPasswordPage.ConfirmInput.ReadOnly = locked;
        RegistrationPasswordPage.CancelRegistrationButton.Text =
            locked && _registrationCompleting ? "Dừng chờ và về đăng nhập" : "Hủy đăng ký";
        UpdateRegistrationExitButtons();
    }

    private void EndRegistrationWait(bool cancel)
    {
        var wait = _registrationWait;
        if (wait is null) return;

        string? command = _registrationCommand;
        _registrationWait = null;
        _registrationCommand = null;
        _registrationCompleting = false;
        SetRegistrationInputsLocked(false);

        if (!cancel) return;
        if (!_isClosing && !_view.IsDisposed && !_view.Disposing && command is not null)
            ShowRegistrationNotice(command);

        wait.Cancel();
    }

    private async Task<RegistrationResponse?> SendRegistrationAsync<T>(
        IServerGateway source, string command, T payload)
    {
        if (_registrationWait is not null || !CanOpenRegistration ||
            !_registrationActive || !ReferenceEquals(_client, source))
            return null;

        int version = _registrationVersion;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(
            _applicationLifetime.Token);

        bool Current() => !_isClosing && !_view.IsDisposed && !_view.Disposing &&
            _registrationActive && version == _registrationVersion &&
            ReferenceEquals(_client, source) && !wait.IsCancellationRequested;

        _registrationWait = wait;
        _registrationCommand = command;
        _registrationCompleting = command == RegistrationMessageTypes.Complete;
        SetRegistrationInputsLocked(true);

        RegistrationResponse result;
        try
        {
            result = await source.SendAsync<T, RegistrationResponse>(
                command, payload, wait.Token)
                ?? throw new InvalidDataException("Thiếu phản hồi đăng ký.");
        }
        catch (TimeoutException) when (Current() && CanOpenRegistration)
        {
            // Trong TcpClientAgent, hết hạn khi truyền là IOException.
            SetStatus(command == RegistrationMessageTypes.VerifyOtp
                ? "Chưa gửi được yêu cầu. Nhập lại mã nếu còn hạn."
                : "Chưa gửi được yêu cầu. Hãy thử lại khi sẵn sàng.", error: true);
            return null;
        }
        catch (Exception ex)
        {
            bool current = Current();
            bool transportError = ex is IOException or InvalidDataException or
                System.Net.Sockets.SocketException or System.Text.Json.JsonException or
                OperationCanceledException or ObjectDisposedException or TimeoutException;

            if (current)
            {
                EndRegistrationWait(cancel: false);
                ShowPage("login");
                ShowRegistrationNotice(command);
                SetStatus(_loginPage.RegistrationNotice.Text, error: true);
            }

            // Hủy giữa một frame TCP có thể đã làm hỏng kết nối cũ.
            if (!_isClosing && !_view.IsDisposed && !_view.Disposing &&
                ReferenceEquals(_client, source) &&
                (source.State == ConnectionState.Disconnected || (current && transportError)))
                await HandleNetworkFailureAsync();

            return null;
        }
        finally
        {
            if (ReferenceEquals(_registrationWait, wait))
                EndRegistrationWait(cancel: false);
        }

        if (!Current()) return null;
        if (!CanOpenRegistration)
        {
            ShowPage("login");
            ShowRegistrationNotice(command);
            if (source.State == ConnectionState.Disconnected &&
                ReferenceEquals(_client, source))
                await HandleNetworkFailureAsync();
            return null;
        }

        if (command != RegistrationMessageTypes.Complete && !result.IsSuccess &&
            await HandleRegistrationRejectionAsync(result.ErrorCode))
            return null;
        return result;
    }

    private async Task<bool> HandleRegistrationRejectionAsync(string? code)
    {
        switch (code)
        {
            case "REGISTRATION_RATE_LIMITED":
                SetStatus("Quá nhiều yêu cầu. Hãy đợi rồi thử lại khi được phép.", error: true);
                return true;
            case "REGISTRATION_MACHINE_REQUIRED":
            case "MACHINE_NOT_VERIFIED":
                if (_client is { } current && await ResetConnectionAsync(current) &&
                    !_isClosing && !_view.IsDisposed && !_view.Disposing && _client is null)
                {
                    ShowPage("machine");
                    SetStatus("Hãy xác thực máy lại trước khi đăng ký.", error: true);
                }
                return true;
            case "REGISTRATION_SESSION_ACTIVE":
                ShowPage("login");
                SetStatus("Server báo máy còn phiên hoạt động. Hãy kiểm tra phiên.", error: true);
                return true;
            case "REGISTRATION_TLS_REQUIRED":
                ShowPage("login");
                SetStatus("Đăng ký qua mạng cần TLS. Hãy kiểm tra cấu hình kết nối.", error: true);
                return true;
            case "E001":
            case "INVALID_MESSAGE_TYPE":
                ShowPage("login");
                SetStatus("Server chưa hỗ trợ lệnh đăng ký này.", error: true);
                return true;
            case "REGISTRATION_INVALID_REQUEST":
                ShowPage("login");
                SetStatus("Yêu cầu đăng ký không hợp lệ. Kiểm tra phiên bản Client và Server.", error: true);
                return true;
            default:
                return false;
        }
    }
}
