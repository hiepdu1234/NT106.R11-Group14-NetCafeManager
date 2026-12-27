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
using NetCafeManager.Client.Controllers;

namespace NetCafeManager.Client;

public sealed class MainForm : Form
{
    private readonly Dictionary<string, Control> _pages = new(StringComparer.Ordinal);
    private readonly List<Button> _buttons = new();
    private readonly Panel _pageHost = new()
    {
        Dock = DockStyle.Fill,
        BackColor = Theme.Surface,
        Margin = Padding.Empty
    };
    private readonly Label _status = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft,
        AutoEllipsis = true,
        AccessibleName = "Thông báo trạng thái",
        Text = "Hãy thiết lập thiết bị và kết nối tới Server."
    };
    private readonly Label _connectionStatus = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        AccessibleName = "Trạng thái kết nối Server",
        Font = new Font("Segoe UI", 9, FontStyle.Bold),
        ForeColor = Theme.Error,
        Text = "Chưa kết nối"
    };
    private readonly Label _deviceBadge = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleRight,
        ForeColor = Theme.Cyan,
        Font = new Font("Segoe UI", 9, FontStyle.Bold),
        AccessibleName = "Thông tin thiết bị"
    };

    private readonly MachineSetupControl _machinePage = new();
    private readonly ForgotPasswordControl _forgotPage = new();
    private readonly LoginControl _loginPage = new();
    private readonly RegistrationControl _registrationPage = new();
    private readonly RegistrationOtpControl _registrationOtpPage = new();

    private readonly RegistrationPasswordControl _registrationPasswordPage = new();
    private readonly RecoveryOtpControl _otpPage = new();
    private readonly ResetPasswordControl _resetPage = new();
    private readonly ClientDashboardControl _clientPage = new();
    private readonly AdminPageControl _adminPage;
    private readonly MaintenanceLockControl _maintenancePage = new();
    private readonly MaintenanceLockControl _updatePage = new();
    private readonly ErrorProvider _errors = new();
    private Button? _reconnectButton;
    private string _currentPage = "";
    private readonly ClientController _controller;
    private readonly bool _mockMode;

    internal MachineSetupControl MachinePage => _machinePage;
    internal ForgotPasswordControl ForgotPage => _forgotPage;
    internal LoginControl LoginPage => _loginPage;
    internal RegistrationControl RegistrationPage => _registrationPage;
    internal RegistrationOtpControl RegistrationOtpPage => _registrationOtpPage;

    internal RegistrationPasswordControl RegistrationPasswordPage => _registrationPasswordPage;
    internal RecoveryOtpControl OtpPage => _otpPage;
    internal ResetPasswordControl ResetPage => _resetPage;
    internal ClientDashboardControl ClientPage => _clientPage;
    internal AdminPageControl AdminPage => _adminPage;
    internal MaintenanceLockControl MaintenancePage => _maintenancePage;
    internal MaintenanceLockControl UpdatePage => _updatePage;
    internal IReadOnlyList<Button> Buttons => _buttons;
    internal Button? ReconnectButton => _reconnectButton;
    internal ErrorProvider Errors => _errors;

    public MainForm() : this(() => new TcpServerGateway())
    {
    }

    /// <summary>Được gọi một lần khi Server đã trả lời heartbeat của máy này.</summary>
    internal void NotifyWhenOnline(Action? signal) => _controller.SignalOnline = signal;

    internal MainForm(Func<IServerGateway> gatewayFactory, MockScenario? mock = null)
    {
        _mockMode = mock is not null;
        Text = _mockMode ? $"NetCafeManager | MOCK – {mock!.Name} (không kết nối thật)" : "NetCafeManager | Đăng nhập";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Font;
        MinimumSize = new Size(1050, 680);
        ClientSize = new Size(1240, 760);
        Font = new Font("Segoe UI", 10);
        BackColor = Theme.Background;

        _errors.ContainerControl = this;
        _errors.BlinkStyle = ErrorBlinkStyle.NeverBlink;
        _controller = new ClientController(this, gatewayFactory, mock);
        _adminPage = new AdminPageControl(new AdminDashboardControl(
            _controller.SendAdminAsync,
            (message, error) => SetStatus(message, error: error, success: !error)));
        FormClosing += _controller.OnFormClosing;
        FormClosed += (_, _) => _errors.Dispose();
        _controller.Initialize();
        BuildLayout();
        BuildPages();
        UpdateDeviceBadge();
        ShowPage("machine");
        Shown += async (_, _) => await _controller.InitializeStartupAsync();
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Background,
            ColumnCount = 1,
            RowCount = 3,
            Margin = Padding.Empty
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 92));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
        Controls.Add(root);

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Navy,
            Padding = new Padding(30, 10, 30, 10),
            ColumnCount = 2,
            RowCount = 2,
            Margin = Padding.Empty
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 72));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 62));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 38));

        var brand = new Label
        {
            Text = _mockMode ? "NETCAFE MANAGER | MOCK" : "NETCAFE MANAGER",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.BottomLeft,
            Font = new Font("Segoe UI", 19, FontStyle.Bold),
            ForeColor = Theme.Surface,
            AccessibleName = "NetCafe Manager"
        };
        var subtitle = new Label
        {
            Text = _mockMode
                ? "Chỉ dùng dữ liệu thử nghiệm – không có Server thật"
                : "Đăng nhập chung cho khách hàng và quản trị viên | Phiên bản " +
                  ProtocolVersions.OfProgram(typeof(MainForm).Assembly),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(203, 213, 225),
            Font = new Font("Segoe UI", 10)
        };
        header.Controls.Add(brand, 0, 0);
        header.Controls.Add(subtitle, 0, 1);
        header.Controls.Add(_deviceBadge, 1, 0);
        header.SetRowSpan(_deviceBadge, 2);
        root.Controls.Add(header, 0, 0);

        var center = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Background,
            Padding = new Padding(0, 20, 0, 20),
            ColumnCount = 3,
            RowCount = 1,
            Margin = Padding.Empty
        };
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 8));
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 84));
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 8));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _pageHost.Paint += (_, e) =>
        {
            using var border = new Pen(Theme.Border);
            e.Graphics.DrawRectangle(
                border, 0, 0, _pageHost.ClientSize.Width - 1, _pageHost.ClientSize.Height - 1);
        };
        center.Controls.Add(_pageHost, 1, 0);
        root.Controls.Add(center, 0, 1);

        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Surface,
            Padding = new Padding(18, 5, 18, 5),
            ColumnCount = 3,
            RowCount = 1,
            Margin = Padding.Empty
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 235));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 175));
        footer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _status.Font = new Font("Segoe UI", 9);
        _status.ForeColor = Theme.TextSecondary;
        _reconnectButton = NewButton("Kết nối lại Server");
        _reconnectButton.Dock = DockStyle.Fill;
        _reconnectButton.Height = 36;
        _reconnectButton.Margin = new Padding(5, 2, 0, 2);
        _reconnectButton.Click += async (_, _) =>
            await _controller.StartReconnectAsync(failedClient: null, automatic: false);
        footer.Controls.Add(_connectionStatus, 0, 0);
        footer.Controls.Add(_status, 1, 0);
        footer.Controls.Add(_reconnectButton, 2, 0);
        root.Controls.Add(footer, 0, 2);
    }

    private void BuildPages()
    {
        _machinePage.PairRequested += async (_, _) =>
            await _controller.ExecuteAsync(_controller.PairMachineAsync);

        _machinePage.HandshakeRequested += async (_, _) =>
            await _controller.ExecuteAsync(_controller.HandshakeAsync);

        _machinePage.SetupWizardRequested += async (_, _) =>
            await _controller.ExecuteAsync(_controller.OpenSetupWizardAsync);

        _machinePage.BackRequested += (_, _) =>
            ShowPage("login");

        _machinePage.ForgotPasswordRequested += (_, _) =>
            ShowPage("forgot");

        _buttons.AddRange(new[]
        {
            _machinePage.PairButton,
            _machinePage.HandshakeButton,
            _machinePage.SetupWizardButton,
            _machinePage.BackButton,
            _machinePage.ForgotPasswordButton
        });

        RegisterPage("machine", _machinePage);

        _loginPage.LoginRequested += async (_, _) =>
            await _controller.ExecuteAsync(_controller.LoginAsync);

        _loginPage.MachineSetupRequested += (_, _) =>
            ShowPage("machine");

        _loginPage.ForgotPasswordRequested += (_, _) =>
            ShowPage("forgot");

        _buttons.AddRange(new[]
        {
            _loginPage.LoginButton,
            _loginPage.MachineSetupButton,
            _loginPage.ForgotPasswordButton,
            _loginPage.RegistrationButton
        });

        RegisterPage("login", _loginPage);

        _loginPage.RegistrationRequested += (_, _) => _controller.BeginRegistration();
        _registrationPage.ContinueRequested += async (_, _) =>
            await _controller.ExecuteAsync(
                _controller.ContinueRegistrationAsync);
        _registrationPage.BackRequested += (_, _) => ShowPage("login");
        _registrationOtpPage.VerifyRequested += async (_, _) =>
       await _controller.ExecuteAsync(
           _controller.VerifyRegistrationOtpAsync);
        _registrationOtpPage.ResendRequested += async (_, _) =>
            await _controller.ExecuteAsync(
                _controller.ResendRegistrationOtpAsync);
        _registrationOtpPage.BackRequested += (_, _) => _controller.BackToRegistration();
        _buttons.AddRange(new[] { _registrationPage.ContinueButton, _registrationPage.BackButton,
            _registrationOtpPage.VerifyButton, _registrationOtpPage.ResendButton, _registrationOtpPage.BackButton });
        RegisterPage("registration", _registrationPage);
        RegisterPage("registration-otp", _registrationOtpPage);
        RegisterPage("registration-password", _registrationPasswordPage);
        _buttons.AddRange(new[]
        {
            _registrationPasswordPage.CompleteButton,
            _registrationPasswordPage.BackButton,
            _registrationPasswordPage.CancelRegistrationButton
        });

        _registrationPasswordPage.ClockTick += (_, _) =>
            _controller.RefreshRegistrationPasswordUi();
        _registrationPasswordPage.CompleteButton.Click += async (_, _) =>
         await _controller.ExecuteAsync(
             _controller.CompleteRegistrationAsync);
        _registrationPasswordPage.BackButton.Click += (_, _) =>
            _controller.BackToRegistration();
        _registrationPasswordPage.CancelRegistrationButton.Click += (_, _) =>
            ShowPage("login");

        _clientPage.PurchaseRequested += async (_, _) => await _controller.ExecuteAsync(_controller.PurchaseProductAsync);
        _clientPage.RefreshProductsRequested += async (_, _) => await _controller.ExecuteAsync(() => _controller.LoadProductsAsync());
        _clientPage.LogoutRequested += async (_, _) => await _controller.ExecuteAsync(_controller.EndSessionAsync);
        _buttons.AddRange(new[] { _clientPage.PurchaseButton, _clientPage.RefreshProductsButton, _clientPage.LogoutButton });
        RegisterPage("client-dashboard", _clientPage);

        _adminPage.LogoutRequested += async (_, _) => await _controller.ExecuteAsync(_controller.EndSessionAsync);
        _adminPage.TwoFactorRequested += async (_, _) => await _controller.ExecuteAsync(_controller.OpenTwoFactorAsync);
        _buttons.AddRange([_adminPage.LogoutButton, _adminPage.TwoFactorButton]);
        RegisterPage("admin-dashboard", _adminPage);
        RegisterPage("maintenance", _maintenancePage);
        RegisterPage("updating", _updatePage);

        // Forgot Password - Giai đoạn 2.5

        _forgotPage.RequestOtpRequested += async (_, _) =>
            await _controller.ExecuteAsync(_controller.RequestOtpAsync);

        _forgotPage.PreviewOtpRequested += (_, _) =>
        {
            ShowPage("otp");

            SetStatus(
                "Chế độ xem trước: muốn xác minh OTP cần yêu cầu mã trước.");
        };

        _forgotPage.BackRequested += (_, _) =>
            ShowPage("login");

        _buttons.AddRange(new[]
        {
            _forgotPage.RequestOtpButton,
            _forgotPage.PreviewOtpButton,
            _forgotPage.BackButton
        });

        RegisterPage("forgot", _forgotPage);

        // Recovery OTP
        _otpPage.VerifyOtpRequested += async (_, _) => await _controller.ExecuteAsync(_controller.VerifyOtpAsync);
        _otpPage.PreviewResetRequested += (_, _) =>
        {
            ShowPage("reset");
            SetStatus("Chỉ xem giao diện. Phải xác minh OTP thành công mới được đặt lại mật khẩu.");
        };
        _otpPage.BackRequested += (_, _) => ShowPage("forgot");
        _buttons.AddRange(new[] { _otpPage.VerifyOtpButton, _otpPage.PreviewResetButton, _otpPage.BackButton });
        RegisterPage("otp", _otpPage);

        // Reset Password
        _resetPage.ResetRequested += async (_, _) => await _controller.ExecuteAsync(_controller.ResetPasswordAsync);
        _resetPage.BackRequested += (_, _) => ShowPage("otp");
        _buttons.AddRange(new[] { _resetPage.ResetButton, _resetPage.BackButton });
        RegisterPage("reset", _resetPage);
    }

    private Button NewButton(
    string text, bool isPrimary = false)
    {
        Button button = PageUi.NewButton(text, isPrimary);

        _buttons.Add(button);

        return button;
    }

    private void RegisterPage(string key, Control page)
    {
        _pages.Add(key, page);
        _pageHost.Controls.Add(page);
    }

    internal void ShowPage(string key)
    {
        // Khi máy bảo trì hoặc gặp sự cố, mọi trang khác đều bị thay bằng màn hình khóa.
        if (_controller.IsMaintenanceLocked)
            key = "maintenance";
        else if (_controller.IsSwitchingProgram)
            key = "updating";

        // Cấu hình đã lưu không đồng nghĩa với máy đã được Server xác thực.
        if (key == "login" && !_controller.CanOpenLogin)
            key = "machine";
        static bool IsRegistrationPage(string name) =>
            name is "registration" or "registration-otp" or "registration-password";

        if (IsRegistrationPage(key) && !_controller.CanOpenRegistration)
            key = "machine";

        if (key == "registration-password" && !_controller.CanOpenRegistrationPassword)
            key = "login";

        if (IsRegistrationPage(_currentPage) && !IsRegistrationPage(key))
            _controller.ResetRegistration();
        if (_currentPage == "login" && key != "login")
        {
            _loginPage.PasswordInput.Clear();
            if (key != "machine")
                _loginPage.RegistrationNotice.Visible = false;
        }
       
        
        if (_currentPage == "reset" && key != "reset")
        {
            _resetPage.NewPasswordInput.Clear();
            _resetPage.ConfirmPasswordInput.Clear();
        }
        if (_currentPage == "machine" && key != "machine")
            _machinePage.EnrollmentCodeInput.Clear();
        if (_currentPage == "otp" && key != "otp" && key != "reset")
            _otpPage.OtpInput.Clear();
        if (key is "login" or "machine")
        {
            _otpPage.OtpInput.Clear();
            _controller.ResetRecoveryStage();
        }

        _currentPage = key;
        _errors.Clear();
        foreach (KeyValuePair<string, Control> page in _pages)
            page.Value.Visible = page.Key == key;
        _pages[key].BringToFront();

        AcceptButton = key switch
        {
            "machine" => _machinePage.DefaultButton,
            "login" => _loginPage.LoginButton,
            "registration" => _registrationPage.ContinueButton,
            "registration-otp" => _registrationOtpPage.VerifyButton,
            "registration-password" => _registrationPasswordPage.CompleteButton,
            "client-dashboard" => _clientPage.LogoutButton,
            "admin-dashboard" => _adminPage.LogoutButton,
            "forgot" => _forgotPage.RequestOtpButton,
            "otp" => _otpPage.VerifyOtpButton,
            "reset" => _resetPage.ResetButton,
            _ => null
        };
        _controller.UpdateButtonStates();
        SetStatus("Sẵn sàng. Chưa gửi yêu cầu tới Server.");
        if (IsHandleCreated)
        {
            Control focus = key switch
            {
                "machine" => _machinePage.FirstInput,
                "login" => _loginPage.UsernameInput,
                "registration" => _registrationPage.FullNameInput,
                "registration-otp" => _registrationOtpPage.OtpInput,
                "registration-password" => _registrationPasswordPage.PasswordInput,
                "forgot" => _forgotPage.IdentifierInput,
                "otp" => _otpPage.OtpInput,
                "reset" => _resetPage.NewPasswordInput,
                _ => _pageHost
            };
            focus.Focus();
        }
    }

    internal void UpdateDeviceBadge()
    {
        string mode = _machinePage.DeviceModeInput.SelectedItem is WorkstationMode.Administration
            ? "MÁY QUẢN TRỊ"
            : "MÁY KHÁCH";
        string machineName = string.IsNullOrWhiteSpace(_machinePage.MachineNameInput.Text)
            ? "CHƯA ĐẶT TÊN"
            : _machinePage.MachineNameInput.Text.Trim();
        _deviceBadge.Text = $"{mode}\n{machineName}";
        _deviceBadge.AccessibleName = $"{mode}, {machineName}";
    }

    internal void SetStatus(string message, bool error = false, bool success = false)
    {
        _status.ForeColor = error
            ? Theme.Error
            : success ? Theme.Success : Theme.TextSecondary;
        _status.Text = message;
    }

    internal bool Require(TextBox field, string message)
    {
        if (!string.IsNullOrWhiteSpace(field.Text)) return true;
        _errors.SetError(field, message);
        SetStatus(message, error: true);
        field.Focus();
        return false;
    }

    /// <summary>Loại máy do Server trả về, hiện ở trang thiết lập để biết vì sao không đổi được.</summary>
    internal string? DeviceTypeNote;

    internal void RenderConnectionState(ConnectionDisplayState state)
    {
        (string text, Color color) = state switch
        {
            ConnectionDisplayState.Connecting => ("Đang kết nối", Theme.Cyan),
            ConnectionDisplayState.Connected => ("Đã kết nối\nChưa xác thực máy", Theme.Cyan),
            ConnectionDisplayState.AuthenticatingMachine => ("Đã kết nối\nĐang xác thực máy", Theme.Cyan),
            ConnectionDisplayState.MachineVerified => ("Đã kết nối\nĐã xác thực máy", Theme.Success),
            ConnectionDisplayState.Lost => ("Mất kết nối", Theme.Error),
            ConnectionDisplayState.Reconnecting => ("Đang kết nối lại", Color.DarkOrange),
            ConnectionDisplayState.Rejected => ("Server từ chối kết nối / xác thực", Theme.Error),
            ConnectionDisplayState.InvalidCertificate => ("Chứng thư TLS không hợp lệ", Theme.Error),
            ConnectionDisplayState.TlsFailed => ("Kết nối TLS thất bại", Theme.Error),
            ConnectionDisplayState.ConnectionFailed => ("Kết nối thất bại", Theme.Error),
            _ => ("Chưa kết nối", Theme.TextSecondary)
        };
        _connectionStatus.Text = text;
        _connectionStatus.ForeColor = color;
        _machinePage.MachineStatusLabel.Text = text.Replace('\n', ' ') +
            (state == ConnectionDisplayState.MachineVerified ? DeviceTypeNote : null);
        _machinePage.MachineStatusLabel.ForeColor = color;
    }
}
