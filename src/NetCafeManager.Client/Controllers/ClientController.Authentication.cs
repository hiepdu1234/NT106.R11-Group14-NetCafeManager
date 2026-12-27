using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Sessions;
using static NetCafeManager.Client.PageUi;
using NetCafeManager.Client.Pages;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    private void InvalidateRecovery()
    {
        _recoveryStage = RecoveryStage.None;
        _otpPage.OtpInput.Clear();
        _resetPage.NewPasswordInput.Clear();
        _resetPage.ConfirmPasswordInput.Clear();
        UpdateButtonStates();
    }

    private UserRole SelectedRole() =>
        _forgotPage.RecoveryRoleInput.SelectedItem is UserRole role ? role : UserRole.Client;

    internal async Task LoginAsync()
    {
        EnsureMachineVerified();
        if (_isClosing) return;
        if (_authenticated)
            throw new InvalidOperationException("Hãy đăng xuất phiên hiện tại trước khi đăng nhập lại.");
        if (_remoteLocked)
            throw new InvalidOperationException("Máy đang bị khóa. Hãy liên hệ quản trị viên.");
        if (!Require(_loginPage.UsernameInput, "Vui lòng nhập tên đăng nhập.")) return;
        if (!Require(_loginPage.PasswordInput, "Vui lòng nhập mật khẩu.")) return;

        string username = _loginPage.UsernameInput.Text.Trim();
        string password = _loginPage.PasswordInput.Text;
        IServerGateway source = _client!;
        bool serverAccepted = false;
        try
        {
            LoginResponse result;
            using (var loginTimeout = new CancellationTokenSource(ClientTimeouts.UserAction))
            {
                result =
                await SendResultOnClientAsync<LoginResponse, LoginRequest>(
                    source,
                    NetworkMessageTypes.AuthLogin,
                    new LoginRequest(username, password),
                    loginTimeout.Token);
            }

            if (result.ErrorCode == TwoFactorErrorCodes.CodeRequired)
            {
                if (await AskSecondFactorAsync(source, username) is not { } completed) return;
                result = completed;
            }

            // Tính từ đây: người dùng có thể mất vài phút để mở điện thoại lấy mã.
            using var timeout = new CancellationTokenSource(ClientTimeouts.UserAction);
            serverAccepted = result.IsSuccess;
            if (!ReferenceEquals(_client, source) || !CanOpenLogin || _isClosing)
                throw new InvalidOperationException("Kết nối đã thay đổi. Hãy xác thực máy và đăng nhập lại.");
            if (!result.IsSuccess)
            {
                SetStatus(result.Message, error: true);
                MessageBox.Show(_view, result.Message, "Đăng nhập thất bại",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (result.User is null ||
                string.IsNullOrWhiteSpace(result.SessionToken))
            {
                throw new InvalidDataException(
                    "Server không trả thông tin xác thực hợp lệ.");
            }

            string targetPage = result.User.Role switch
            {
                UserRole.Client => "client-dashboard",
                UserRole.Administrator => "admin-dashboard",
                _ => throw new InvalidOperationException("Vai trò tài khoản do Server trả về không được hỗ trợ.")
            };
            WorkstationMode requiredMode = result.User.Role == UserRole.Client
                ? WorkstationMode.Client
                : WorkstationMode.Administration;
            if (SelectedMode() != requiredMode)
            {
                await SendOnClientAsync(
                    source,
                    NetworkMessageTypes.AuthLogout,
                    new { },
                    timeout.Token);
                serverAccepted = false;
                string modeName = requiredMode == WorkstationMode.Administration
                    ? "Máy quản trị"
                    : "Máy khách";
                throw new InvalidOperationException(
                    $"Tài khoản này phải đăng nhập trên thiết bị được cấu hình là {modeName}.");
            }

            // Phien su dung phai mo tren dung TCP connection vua dang nhap.
            if (result.User.Role == UserRole.Client)
            {
                SessionResult<UsageSessionSummary> started =
                 await SendResultOnClientAsync<
                     SessionResult<UsageSessionSummary>,
                     object>(
                     source,
                     NetworkMessageTypes.SessionStart,
                     new { },
                     timeout.Token);
                if (!ReferenceEquals(_client, source) || !CanOpenLogin || _isClosing)
                    throw new InvalidOperationException("Kết nối đã thay đổi trong lúc khởi tạo phiên.");
                if (!started.IsSuccess || started.Value is null)
                    throw new InvalidOperationException(started.Message);
                _activeSession = started.Value;
                ResetBalanceWarning();
                _clientPage.WelcomeLabel.Text =
                    $"Xin chào {result.User.Username}. Số dư hiện tại: " +
                    $"{started.Value.RemainingBalance:N0} đồng.";
                _clientPage.SessionLabel.Text =
                    $"Phiên #{started.Value.SessionId} đã bắt đầu lúc " +
                    $"{started.Value.StartedAt.ToLocalTime():HH:mm:ss}.";
                await LoadProductsAsync(timeout.Token);
            }
            else
            {
                _adminWelcome = $"Xin chào {result.User.Username}. Bạn đã đăng nhập với quyền quản trị.";
                _adminPage.WelcomeLabel.Text = _adminWelcome;
                // Dashboard data is loaded independently after authentication.
            }
            if (!ReferenceEquals(_client, source) || !CanOpenLogin || _isClosing || _remoteLocked || IsMaintenanceLocked)
                throw new InvalidOperationException("Trạng thái thiết bị đã thay đổi. Hãy xác thực và đăng nhập lại.");
            _authenticated = true;
            ShowPage(targetPage);
            UpdateButtonStates();
            SetStatus($"Đăng nhập thành công: {username}.", success: true);
            if (result.User.Role == UserRole.Administrator)
            {
                _adminPage.Dashboard.StartSession();
                _ = ShowTwoFactorNoteAsync();
            }
        }
        catch (Exception ex)
        {
            // Server có thể đã tạo token/phiên dù Client chưa mở được Dashboard.
            // Bị từ chối vì nghiệp vụ (hết tiền, máy bận): đăng xuất và ở lại trang đăng nhập.
            // Lỗi khác: đóng đúng kết nối này để Server dọn phiên, không đóng kết nối mới do reconnect tạo.
            if (serverAccepted && ReferenceEquals(_client, source) &&
                !(ex is InvalidOperationException && await TryLogoutAfterRefusalAsync(source)))
            {
                if (await ResetConnectionAsync(source) && !_isClosing)
                    ShowPage("machine");
            }
            throw;
        }
        finally
        {
            _loginPage.PasswordInput.Clear();
        }
    }

    private async Task<bool> TryLogoutAfterRefusalAsync(IServerGateway source)
    {
        if (!CanOpenLogin || _isClosing) return false;
        try
        {
            using var timeout = new CancellationTokenSource(ClientTimeouts.UserAction);
            await CloseSessionOnServerAsync(source, "DangXuat", timeout.Token);
            ClearSessionDisplay();
            ShowPage("login");
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal async Task RequestOtpAsync()
    {
        if (!Require(_forgotPage.IdentifierInput, "Vui lòng nhập tên đăng nhập hoặc email.")) return;
        string identifier = _forgotPage.IdentifierInput.Text.Trim();
        _recoveryStage = RecoveryStage.None;
        using var timeout = new CancellationTokenSource(ClientTimeouts.UserAction);
        PasswordResetResponse result = await SendResultAsync<PasswordResetResponse>(
            NetworkMessageTypes.AuthForgotPassword,
            new RequestPasswordResetRequest(identifier, SelectedRole()),
            timeout.Token);
        if (result?.IsSuccess == true)
        {
            _recoveryStage = RecoveryStage.OtpRequested;
            _otpPage.OtpInput.Clear();
            ShowPage("otp");
            SetStatus(result.Message);
        }
        else
        {
            SetStatus(result?.Message ?? "Server không trả kết quả yêu cầu OTP hợp lệ.", error: true);
        }
    }

    internal async Task VerifyOtpAsync()
    {
        if (_recoveryStage != RecoveryStage.OtpRequested)
        {
            SetStatus("Vui lòng yêu cầu OTP từ màn hình Quên mật khẩu trước.", error: true);
            return;
        }
        if (!Require(_otpPage.OtpInput, "Vui lòng nhập mã OTP.")) return;
        string otp = _otpPage.OtpInput.Text.Trim();
        if (otp.Length != 6 || !otp.All(c => c >= '0' && c <= '9'))
        {
            _errors.SetError(_otpPage.OtpInput, "Mã OTP phải gồm đúng 6 chữ số từ 0 đến 9.");
            SetStatus("Mã OTP phải gồm đúng 6 chữ số từ 0 đến 9.", error: true);
            return;
        }
        using var timeout = new CancellationTokenSource(ClientTimeouts.UserAction);
        PasswordResetResponse result = await SendResultAsync<PasswordResetResponse>(
            NetworkMessageTypes.AuthVerifyOtp,
            new VerifyPasswordResetOtpRequest(
                _forgotPage.IdentifierInput.Text.Trim(), SelectedRole(), otp),
            timeout.Token);
        if (result?.IsSuccess == true)
        {
            _recoveryStage = RecoveryStage.OtpVerified;
            ShowPage("reset");
            SetStatus(result.Message, success: true);
        }
        else
        {
            SetStatus(result?.Message ?? "Không thể xác minh OTP.", error: true);
        }
    }

    internal async Task ResetPasswordAsync()
    {
        if (_recoveryStage != RecoveryStage.OtpVerified)
        {
            SetStatus("Bạn cần xác minh OTP thành công trước khi đặt lại mật khẩu.", error: true);
            return;
        }
        if (!Require(_resetPage.NewPasswordInput, "Vui lòng nhập mật khẩu mới.")) return;
        if (!Require(_resetPage.ConfirmPasswordInput, "Vui lòng xác nhận mật khẩu mới.")) return;
        if (_resetPage.NewPasswordInput.Text.Length is < 8 or > 64)
        {
            _errors.SetError(_resetPage.NewPasswordInput, "Mật khẩu phải có 8 đến 64 ký tự.");
            SetStatus("Mật khẩu mới phải có từ 8 đến 64 ký tự.", error: true);
            return;
        }
        if (_resetPage.NewPasswordInput.Text != _resetPage.ConfirmPasswordInput.Text)
        {
            _errors.SetError(_resetPage.ConfirmPasswordInput, "Hai mật khẩu không giống nhau.");
            SetStatus("Hai mật khẩu mới không trùng nhau.", error: true);
            return;
        }

        string password = _resetPage.NewPasswordInput.Text;
        try
        {
            using var timeout = new CancellationTokenSource(ClientTimeouts.UserAction);
            PasswordResetResponse result = await SendResultAsync<PasswordResetResponse>(
                NetworkMessageTypes.AuthResetPassword,
                new CompletePasswordResetRequest(
                    _forgotPage.IdentifierInput.Text.Trim(), SelectedRole(), _otpPage.OtpInput.Text.Trim(), password),
                timeout.Token);
            if (result?.IsSuccess == true)
            {
                _recoveryStage = RecoveryStage.None;
                _otpPage.OtpInput.Clear();
                await ResetConnectionAsync();
                ShowPage("machine");
                SetStatus(result.Message + " Hãy xác thực máy trước khi đăng nhập lại.", success: true);
                MessageBox.Show(_view, result.Message, "NetCafeManager",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                SetStatus(result?.Message ?? "Không thể đặt lại mật khẩu.", error: true);
            }
        }
        finally
        {
            _resetPage.NewPasswordInput.Clear();
            _resetPage.ConfirmPasswordInput.Clear();
        }
    }
}
