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
    private enum RecoveryStage { None, OtpRequested, OtpVerified }

    private DesktopSettings _settings;
    private readonly MockScenario? _mock;
    private Guid _pendingPurchaseCommandId;
    private int _pendingPurchaseProductId;
    private int _pendingPurchaseQuantity;

    private readonly CancellationTokenSource _applicationLifetime = new();

    private IServerGateway? _client;
    private Task? _reconnectTask;
    private int _reconnectInProgress;
    private int _reconnectRequested;
    private bool _isClosing;
    private bool _allowClose;
    private ConnectionState _connectionState = ConnectionState.Disconnected;
    private UsageSessionSummary? _activeSession;
    private bool _machineVerified;
    // Loại máy Server trả về khi xác thực; khác null thì người dùng không tự đổi được.
    private string? _deviceTypeFromServer;
    private bool _applyingDeviceType;
    private bool _authenticated;
    private const int MaxCachedRemoteCommandResults = 256;
    private bool _remoteLocked;
    private readonly HashSet<Guid> _remoteCommandsInProgress = [];
    private readonly Dictionary<Guid, RemoteCommandResultRequest>
    _remoteCommandResults = [];
    private readonly Queue<Guid> _remoteCommandResultOrder = [];

    private bool _busy;
    private RecoveryStage _recoveryStage;
    private readonly MainForm _view;
    private readonly Func<IServerGateway> _gatewayFactory;
    private MachineSetupControl _machinePage => _view.MachinePage;
    private ForgotPasswordControl _forgotPage => _view.ForgotPage;
    private LoginControl _loginPage => _view.LoginPage;
    private RecoveryOtpControl _otpPage => _view.OtpPage;
    private ResetPasswordControl _resetPage => _view.ResetPage;
    private ClientDashboardControl _clientPage => _view.ClientPage;
    private AdminPageControl _adminPage => _view.AdminPage;
    private IReadOnlyList<Button> _buttons => _view.Buttons;
    private Button? _reconnectButton => _view.ReconnectButton;
    private ErrorProvider _errors => _view.Errors;

    internal ClientController(MainForm view, Func<IServerGateway> gatewayFactory, MockScenario? mock = null)
    {
        _view = view;
        _mock = mock;
        _settings = mock is null ? DesktopSettings.Load() : DesktopSettings.Default with { MachineName = "MOCK-PC" };
        _gatewayFactory = gatewayFactory ?? throw new ArgumentNullException(nameof(gatewayFactory));
    }

    internal bool CanOpenLogin =>
        _machineVerified && _client?.State == ConnectionState.Connected &&
        _connectionState == ConnectionState.Connected;

    internal void Initialize()
    {
        _machinePage.ServerHostInput.Text = _settings.ServerHost;
        _machinePage.ServerPortInput.Text = _settings.ServerPort.ToString();
        _machinePage.UseTlsInput.Checked = _settings.UseTls;
        _machinePage.ServerCertificateInput.Text =
            _settings.ServerCertificateSha256 ?? string.Empty;
        _machinePage.MachineNameInput.Text = _settings.MachineName;
        _machinePage.MachineKeyInput.Text = _mock?.KeyBase64 ?? _settings.TryUnprotectMachineKey() ?? string.Empty;
        _machinePage.DeviceModeInput.Items.AddRange([
            WorkstationMode.Client,
            WorkstationMode.Administration
        ]);
        _machinePage.DeviceModeInput.SelectedItem = _settings.Mode;
        _machinePage.DeviceModeInput.Format += (_, e) =>
        {
            e.Value = e.ListItem is WorkstationMode.Administration
                ? "Máy quản trị"
                : "Máy khách";
        };
        _forgotPage.RecoveryRoleInput.Items.AddRange([UserRole.Client, UserRole.Administrator]);
        _forgotPage.RecoveryRoleInput.SelectedItem = UserRole.Client;
        _forgotPage.RecoveryRoleInput.Format += (_, e) =>
        {
            e.Value = e.ListItem is UserRole.Administrator
                ? "Quản trị viên"
                : "Khách hàng";
        };
        _forgotPage.RecoveryRoleInput.SelectedIndexChanged += (_, _) => InvalidateRecovery();
        _machinePage.MachineNameInput.TextChanged += async (_, _) =>
        {
            UpdateDeviceBadge();
            UpdateButtonStates();
            await InvalidateConnectionSettingsAsync();
        };
        _machinePage.ServerHostInput.TextChanged += async (_, _) =>
        {
            UpdateButtonStates();
            await InvalidateConnectionSettingsAsync();
        };
        _machinePage.ServerPortInput.TextChanged += async (_, _) =>
        {
            UpdateButtonStates();
            await InvalidateConnectionSettingsAsync();
        };
        _machinePage.UseTlsInput.CheckedChanged += async (_, _) =>
        {
            _machinePage.ServerCertificateInput.Enabled = _machinePage.UseTlsInput.Checked;
            await InvalidateConnectionSettingsAsync();
        };
        _machinePage.ServerCertificateInput.TextChanged += async (_, _) =>
            await InvalidateConnectionSettingsAsync();
        _machinePage.MachineKeyInput.TextChanged += async (_, _) =>
        {
            UpdateButtonStates();
            await InvalidateConnectionSettingsAsync();
        };
        _machinePage.DeviceModeInput.SelectedIndexChanged += async (_, _) =>
        {
            UpdateDeviceBadge();
            if (_applyingDeviceType) return;
            await InvalidateConnectionSettingsAsync();
        };

        _machinePage.MachineNameInput.MaxLength = 50;
        _machinePage.MachineKeyInput.MaxLength = 512;
        _machinePage.ServerHostInput.MaxLength = 253;
        _machinePage.ServerPortInput.MaxLength = 5;
        _machinePage.ServerCertificateInput.MaxLength = 95;
        _machinePage.ServerCertificateInput.Enabled = _machinePage.UseTlsInput.Checked;

        // Neu nguoi dung sua tai khoan trong khi dang khoi phuc,
        // phai xac minh OTP lai; khong giu trang thai cu.
        _forgotPage.IdentifierInput.TextChanged += (_, _) => InvalidateRecovery();
        RegistrationOtpPage.ClockTick += (_, _) => RefreshRegistrationOtpUi();
        InitializeHeartbeatDisplay();
        InitializeUpdates();
    }

    internal void ResetRecoveryStage() => _recoveryStage = RecoveryStage.None;
    private void ShowPage(string key) => _view.ShowPage(key);
    private void SetStatus(string message, bool error = false, bool success = false) => _view.SetStatus(message, error, success);
    private void UpdateDeviceBadge() => _view.UpdateDeviceBadge();
    private bool Require(TextBox field, string message) => _view.Require(field, message);

    internal async void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
            if (_allowClose)
            {
                return;
            }

            if (IsSwitchingProgram && e.CloseReason == CloseReason.UserClosing)
            {
                // Tắt giữa chừng thì không còn ai đưa máy về bản cũ nếu bản mới hỏng.
                e.Cancel = true;
                return;
            }

            e.Cancel = true;
            if (_isClosing)
            {
                return;
            }

            _isClosing = true;
            _applicationLifetime.Cancel();
            if (_reconnectButton is not null)
            {
                _reconnectButton.Enabled = false;
            }

            try
            {
                if (_reconnectTask is not null)
                {
                    try
                    {
                        await _reconnectTask;
                    }
                    catch (OperationCanceledException)
                    {
                        // Đóng ứng dụng đã hủy chu kỳ reconnect.
                    }
                }

                await ResetConnectionAsync();
            }
            finally
            {
                _applicationLifetime.Dispose();
                _allowClose = true;
                _view.Close();
            }
        }

    internal void UpdateButtonStates()
    {
        foreach (Button button in _buttons)
        {
            button.Enabled = !_busy && !_isClosing;
        }

        bool connected = _connectionState == ConnectionState.Connected &&
                         _client?.State == ConnectionState.Connected &&
                         _machineVerified;
        bool reconnecting = _connectionState is ConnectionState.Reconnecting or
            ConnectionState.Connecting;
        bool canUseSession = connected &&
                           _authenticated &&
                           _activeSession is not null &&
                           !_remoteLocked &&
                           !_isClosing;

        // Không đổi cấu hình giữa lúc handshake/reconnect đang sử dụng dữ liệu này.
        bool canEditSettings = !_busy && !reconnecting && !_authenticated && !_isClosing;
        _machinePage.ServerHostInput.Enabled = canEditSettings;
        _machinePage.ServerPortInput.Enabled = canEditSettings;
        _machinePage.UseTlsInput.Enabled = canEditSettings;
        _machinePage.ServerCertificateInput.Enabled = canEditSettings && _machinePage.UseTlsInput.Checked;
        _machinePage.MachineNameInput.Enabled = canEditSettings;
        _machinePage.EnrollmentCodeInput.Enabled = canEditSettings;
        _machinePage.PairButton.Enabled = canEditSettings;
        _machinePage.ManualKeyInput.Enabled = canEditSettings;
        _machinePage.MachineKeyInput.Enabled = canEditSettings;
        _machinePage.DeviceModeInput.Enabled = canEditSettings && _deviceTypeFromServer is null;
        _machinePage.BackButton.Enabled = !_busy && CanOpenLogin && !_authenticated;
        _machinePage.ForgotPasswordButton.Enabled = !_busy && !reconnecting && !_authenticated;

        if (_forgotPage.RequestOtpButton is not null)
            _forgotPage.RequestOtpButton.Enabled = !_busy && !reconnecting;
        if (_otpPage.VerifyOtpButton is not null)
            _otpPage.VerifyOtpButton.Enabled = !_busy && !reconnecting &&
                                       _recoveryStage == RecoveryStage.OtpRequested;
        if (_resetPage.ResetButton is not null)
            _resetPage.ResetButton.Enabled = !_busy && !reconnecting &&
                                   _recoveryStage == RecoveryStage.OtpVerified;
        if (_clientPage.LogoutButton is not null)
            _clientPage.LogoutButton.Enabled = !_busy && connected && _authenticated;
        if (_adminPage.LogoutButton is not null)
            _adminPage.LogoutButton.Enabled = !_busy && connected && _authenticated;
        _adminPage.TwoFactorButton.Enabled = !_busy && connected && _authenticated;
        if (_loginPage.MachineSetupButton is not null)
            _loginPage.MachineSetupButton.Enabled = !_busy && !_authenticated &&
                                   _connectionState is not ConnectionState.Reconnecting and
                                   not ConnectionState.Connecting;
        if (_machinePage.HandshakeButton is not null)
            _machinePage.HandshakeButton.Enabled = !_busy && !_authenticated &&
                                       _connectionState == ConnectionState.Disconnected;
        _loginPage.RegistrationButton.Enabled = !_busy && CanOpenRegistration;
        // Apply OTP-specific restrictions after the general button loop.
        RefreshRegistrationOtpUi();
        if (_loginPage.LoginButton is not null)
        {
            _loginPage.LoginButton.Enabled =
                !_busy &&
                connected &&
                !_authenticated &&
                !_remoteLocked &&
                !_isClosing &&
                !reconnecting;
        }
        bool canEnterCredentials =
            connected &&
            !_busy &&
            !_authenticated &&
            !_remoteLocked &&
            !_isClosing &&
            !reconnecting;

        _loginPage.UsernameInput.Enabled =
            canEnterCredentials;

        _loginPage.PasswordInput.Enabled =
            canEnterCredentials;

        if (_clientPage.PurchaseButton is not null)
            _clientPage.PurchaseButton.Enabled = !_busy && canUseSession;
        if (_clientPage.RefreshProductsButton is not null)
            _clientPage.RefreshProductsButton.Enabled = !_busy && canUseSession;
        if (_reconnectButton is not null)
            _reconnectButton.Enabled = !_busy &&
                                       _connectionState == ConnectionState.Disconnected &&
                                       !_isClosing &&
                                       !string.IsNullOrWhiteSpace(_machinePage.ServerHostInput.Text) &&
                                       !string.IsNullOrWhiteSpace(_machinePage.MachineNameInput.Text) &&
                                       !string.IsNullOrWhiteSpace(_machinePage.MachineKeyInput.Text);
    }

    internal async Task ExecuteAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtonStates();
        _errors.Clear();
        try
        {
            await action();
        }
        catch (RequestTransportTimeoutException)
        {
            SetStatus("Yêu cầu TCP quá thời gian; kết nối phải được khôi phục. Kiểm tra kết quả trước khi thử lại giao dịch.", error: true);
            await HandleNetworkFailureAsync();
        }
        catch (TimeoutException)
        {
            SetStatus("Quá thời gian kết nối hoặc chờ gửi yêu cầu. Vui lòng thử lại.", error: true);
        }
        catch (OperationCanceledException)
        {
            SetStatus(_connectionState == ConnectionState.Disconnected
                ? "Yêu cầu tới Server bị timeout. Hãy kiểm tra cấu hình và thử lại."
                : "Yêu cầu tới Server bị timeout. Đang kiểm tra và khôi phục kết nối.", error: true);
            await HandleNetworkFailureAsync();
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            SetStatus(
                $"Mất kết nối tới Server tại {_machinePage.ServerHostInput.Text.Trim()}:{_machinePage.ServerPortInput.Text.Trim()}.",
                error: true);
            await HandleNetworkFailureAsync();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            SetStatus("Phản hồi từ Server không đúng định dạng giao thức.", error: true);
            await HandleNetworkFailureAsync();
        }
        catch (ServerCertificateRejectedException)
        {
            SetStatus("Chứng thư TLS không hợp lệ. Kiểm tra chứng thư và dấu vân tay SHA-256 do nhóm cấp; không tắt xác minh TLS.", error: true);
        }
        catch (System.Security.Authentication.AuthenticationException)
        {
            SetStatus("Không thể thiết lập TLS. Kiểm tra cấu hình Server và chứng thư.", error: true);
        }
        catch (InvalidOperationException ex)
        {
            // Chi hien thi thong bao nghiep vu; khong in mat khau/token/OTP.
            SetStatus(ex.Message, error: true);
        }
        catch (FormatException)
        {
            SetStatus("Khóa máy Base64 không đúng định dạng.", error: true);
        }
        catch (Exception)
        {
            // Khong hien thi stack trace, mat khau, OTP hoac du lieu goi tin.
            SetStatus("Có lỗi khi xử lý yêu cầu. Vui lòng kiểm tra Server.", error: true);
        }
        finally
        {
            _busy = false;
            UpdateButtonStates();
        }
    }

    // TCP được duy trì lâu dài. Chỉ các yêu cầu khôi phục mật khẩu mới được phép
    // mở kết nối chưa xác thực máy; đăng nhập/giao dịch luôn cần handshake hợp lệ.
}
