using System.Globalization;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Dialogs;

internal sealed record SetupWizardOutcome(
    string MachineName,
    string MachineKeyBase64,
    WorkstationMode TargetMode,
    string Message);

internal sealed class SetupWizardDialog : Form
{
    private readonly Func<CancellationToken, Task<SetupStatusResponse>> _loadStatus;
    private readonly Func<CompleteMachineEnrollmentRequest, CancellationToken, Task<SessionResult<MachineEnrollmentCompletedDto>>> _enrollMachine;
    private readonly Func<InitializeFirstAdminRequest, CancellationToken, Task<AdminResult<InitializeFirstAdminResponse>>> _initFirstAdmin;

    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f) };
    private readonly Label _statusLabel = new()
    {
        Dock = DockStyle.Bottom,
        AutoSize = false,
        Height = 42,
        Padding = new Padding(12, 6, 12, 6),
        TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = Theme.TextSecondary,
        Text = "Đang kiểm tra trạng thái thiết lập từ Server..."
    };

    // Enrollment controls

    private readonly TextBox _enrollMachineName = new() { Width = 320, MaxLength = 50 };
    private readonly TextBox _enrollCode = new() { Width = 320, MaxLength = 32, CharacterCasing = CharacterCasing.Upper };
    private readonly Button _enrollButton = new() { Text = "Ghép máy và nhận khóa", AutoSize = true, Height = 36 };

    // First-admin bootstrap controls
    private readonly Label _serverSetupBanner = new()
    {
        AutoSize = true,
        MaximumSize = new Size(490, 0),
        ForeColor = Theme.Navy,
        Font = new Font("Segoe UI", 9f, FontStyle.Bold),
        Margin = new Padding(0, 0, 0, 8)
    };
    private readonly TextBox _bootstrapCode = new() { Width = 320, MaxLength = 128, UseSystemPasswordChar = true };
    private readonly TextBox _adminUsername = new() { Width = 320, MaxLength = 50, Text = "admin" };
    private readonly TextBox _adminFullName = new() { Width = 320, MaxLength = 100, Text = "Quản trị viên hệ thống" };
    private readonly TextBox _adminEmail = new() { Width = 320, MaxLength = 255 };
    private readonly TextBox _adminPassword = new() { Width = 320, MaxLength = 64, UseSystemPasswordChar = true };
    private readonly TextBox _adminConfirmPassword = new() { Width = 320, MaxLength = 64, UseSystemPasswordChar = true };
    private readonly TextBox _defaultHourlyRate = new() { Width = 320, MaxLength = 15, Text = "10000" };
    private readonly TextBox _adminMachineName = new() { Width = 320, MaxLength = 50 };
    private readonly Button _bootstrapButton = new() { Text = "Khởi tạo Admin đầu tiên & cấp khóa máy", AutoSize = true, Height = 36 };

    private bool _running;

    public SetupWizardOutcome? Outcome { get; private set; }

    public SetupWizardDialog(
        string initialMachineName,

        Func<CancellationToken, Task<SetupStatusResponse>> loadStatus,
        Func<CompleteMachineEnrollmentRequest, CancellationToken, Task<SessionResult<MachineEnrollmentCompletedDto>>> enrollMachine,
        Func<InitializeFirstAdminRequest, CancellationToken, Task<AdminResult<InitializeFirstAdminResponse>>> initFirstAdmin)
    {
        _loadStatus = loadStatus ?? throw new ArgumentNullException(nameof(loadStatus));
        _enrollMachine = enrollMachine ?? throw new ArgumentNullException(nameof(enrollMachine));
        _initFirstAdmin = initFirstAdmin ?? throw new ArgumentNullException(nameof(initFirstAdmin));

        Text = "Trình hướng dẫn thiết lập & ghép nối thiết bị (Setup Wizard)";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(560, 520);
        Font = new Font("Segoe UI", 9.5f);

        string suggestedMachine = string.IsNullOrWhiteSpace(initialMachineName)
            ? Environment.MachineName
            : initialMachineName.Trim();
        _enrollMachineName.Text = suggestedMachine;
        _adminMachineName.Text = suggestedMachine;


        _tabs.TabPages.Add(BuildEnrollmentTab());
        _tabs.TabPages.Add(BuildBootstrapTab());

        var closeBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(10, 6, 10, 8)
        };
        var closeButton = new Button { Text = "Đóng", DialogResult = DialogResult.Cancel, Width = 95, Height = 34 };
        closeBar.Controls.Add(closeButton);
        CancelButton = closeButton;

        Controls.Add(_tabs);
        Controls.Add(_statusLabel);
        Controls.Add(closeBar);

        Shown += async (_, _) => await RefreshServerStatusAsync();
        FormClosed += (_, _) => ClearSensitiveInputs();
    }

    private TabPage BuildEnrollmentTab()
    {
        var tab = new TabPage("1. Ghép máy bằng mã một lần") { Padding = new Padding(14) };
        var layout = CreateFormTable();

        var hint = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(490, 0),
            Text = "Nhập mã ghép nối một lần (ví dụ ABCD-EFGH-JKLM-NPQR) do Quản trị viên cấp. " +
                   "Máy là máy khách hay máy quản trị do Quản trị viên chọn khi cấp mã. " +
                   "Mã chỉ sử dụng được một lần; khóa máy nhận về sẽ được mã hóa bằng Windows DPAPI.",
            ForeColor = Theme.TextSecondary,
            Margin = new Padding(0, 0, 0, 12)
        };
        AddSpanRow(layout, hint);

        AddLabeledRow(layout, "Tên máy trạm", _enrollMachineName);
        AddLabeledRow(layout, "Mã ghép một lần", _enrollCode);

        _enrollButton.BackColor = Theme.Primary;
        _enrollButton.ForeColor = Color.White;
        _enrollButton.FlatStyle = FlatStyle.Flat;
        _enrollButton.Margin = new Padding(0, 12, 0, 0);
        _enrollButton.Click += async (_, _) => await RunEnrollmentAsync();
        AddSpanRow(layout, _enrollButton);

        tab.Controls.Add(layout);
        return tab;
    }

    private TabPage BuildBootstrapTab()
    {
        var tab = new TabPage("2. Khởi tạo Admin đầu tiên") { Padding = new Padding(14), AutoScroll = true };
        var layout = CreateFormTable();

        _serverSetupBanner.Text = "Đang kiểm tra xem Server đã có Quản trị viên đầu tiên hay chưa...";
        AddSpanRow(layout, _serverSetupBanner);

        AddLabeledRow(layout, "Mã thiết lập Server", _bootstrapCode);
        AddLabeledRow(layout, "Tên đăng nhập Admin", _adminUsername);
        AddLabeledRow(layout, "Họ tên Admin", _adminFullName);
        AddLabeledRow(layout, "Email Admin", _adminEmail);
        AddLabeledRow(layout, "Mật khẩu (8–64 ký tự)", _adminPassword);
        AddLabeledRow(layout, "Xác nhận mật khẩu", _adminConfirmPassword);
        AddLabeledRow(layout, "Đơn giá giờ (VNĐ)", _defaultHourlyRate);
        AddLabeledRow(layout, "Tên máy quản trị này", _adminMachineName);

        _bootstrapButton.BackColor = Theme.Primary;
        _bootstrapButton.ForeColor = Color.White;
        _bootstrapButton.FlatStyle = FlatStyle.Flat;
        _bootstrapButton.Margin = new Padding(0, 10, 0, 0);
        _bootstrapButton.Click += async (_, _) => await RunFirstAdminBootstrapAsync();
        AddSpanRow(layout, _bootstrapButton);

        tab.Controls.Add(layout);
        return tab;
    }

    private async Task RefreshServerStatusAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(ClientTimeouts.ConnectAndVerify);
            SetupStatusResponse status = await _loadStatus(timeout.Token);
            _defaultHourlyRate.Text = status.DefaultHourlyRate.ToString("0.##", CultureInfo.InvariantCulture);

            if (status.HasAdministrator || status.IsSystemConfigured)
            {
                _serverSetupBanner.Text = "Hệ thống ĐÃ được khởi tạo Admin đầu tiên. Hãy dùng tab 1 để ghép máy mới.";
                _serverSetupBanner.ForeColor = Theme.Success;
                _bootstrapButton.Enabled = false;
                SetWizardStatus("Đã kết nối Server. Hệ thống đã có Admin; sẵn sàng ghép máy bằng mã một lần.", error: false);
            }
            else
            {
                _serverSetupBanner.Text = "Server mới: CHƯA có tài khoản Quản trị viên. Hãy nhập mã thiết lập ban đầu để tạo Admin đầu tiên.";
                _serverSetupBanner.ForeColor = Theme.Cyan;
                _tabs.SelectedIndex = 1;
                SetWizardStatus("Server chưa có Admin đầu tiên. Bạn có thể khởi tạo ngay ở tab 2.", error: false);
            }
        }
        catch (Exception ex)
        {
            _serverSetupBanner.Text = "Không đọc được trạng thái thiết lập từ Server.";
            _serverSetupBanner.ForeColor = Theme.Error;
            SetWizardStatus($"Lỗi kiểm tra Server: {ex.Message}", error: true);
        }
    }

    private async Task RunEnrollmentAsync()
    {
        if (_running) return;
        string name = _enrollMachineName.Text.Trim();
        string code = _enrollCode.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(code))
        {
            SetWizardStatus("Vui lòng nhập đầy đủ Tên máy và Mã ghép một lần.", error: true);
            return;
        }

        await ExecuteWizardStepAsync(async token =>
        {
            SessionResult<MachineEnrollmentCompletedDto> result = await _enrollMachine(
                new CompleteMachineEnrollmentRequest(name, code),
                token);
            if (!result.IsSuccess || result.Value is null)
            {
                SetWizardStatus(result.Message, error: true);
                return;
            }

            Outcome = new SetupWizardOutcome(
                result.Value.ComputerName,
                result.Value.MachineKeyBase64,
                Controllers.ClientController.ToWorkstationMode(result.Value.DeviceType),
                result.Message);
            DialogResult = DialogResult.OK;
            Close();
        });
    }

    private async Task RunFirstAdminBootstrapAsync()
    {
        if (_running) return;
        if (!decimal.TryParse(
                _defaultHourlyRate.Text.Trim(),
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out decimal rate) || rate <= 0m)
        {
            SetWizardStatus("Đơn giá giờ mặc định phải là số dương (ví dụ 10000).", error: true);
            return;
        }

        var request = new InitializeFirstAdminRequest(
            _bootstrapCode.Text.Trim(),
            _adminUsername.Text.Trim(),
            _adminEmail.Text.Trim(),
            _adminFullName.Text.Trim(),
            _adminPassword.Text,
            _adminConfirmPassword.Text,
            rate,
            _adminMachineName.Text.Trim());

        await ExecuteWizardStepAsync(async token =>
        {
            AdminResult<InitializeFirstAdminResponse> result = await _initFirstAdmin(request, token);
            if (!result.IsSuccess || result.Value is null)
            {
                SetWizardStatus(result.Message, error: true);
                return;
            }

            Outcome = new SetupWizardOutcome(
                result.Value.AdminMachineName,
                result.Value.AdminMachineKeyBase64,
                WorkstationMode.Administration,
                result.Message);
            DialogResult = DialogResult.OK;
            Close();
        });
    }

    private async Task ExecuteWizardStepAsync(Func<CancellationToken, Task> step)
    {
        _running = true;
        _enrollButton.Enabled = false;
        _bootstrapButton.Enabled = false;
        SetWizardStatus("Đang xử lý yêu cầu với Server...", error: false);
        try
        {
            using var timeout = new CancellationTokenSource(ClientTimeouts.ConnectAndVerify);
            await step(timeout.Token);
        }
        catch (Exception ex)
        {
            SetWizardStatus($"Không hoàn tất được yêu cầu: {ex.Message}", error: true);
        }
        finally
        {
            _running = false;
            if (!IsDisposed)
            {
                _enrollButton.Enabled = true;
                _bootstrapButton.Enabled = true;
            }
        }
    }

    private void SetWizardStatus(string text, bool error)
    {
        if (IsDisposed) return;
        _statusLabel.Text = text;
        _statusLabel.ForeColor = error ? Theme.Error : Theme.TextSecondary;
    }

    private void ClearSensitiveInputs()
    {
        _enrollCode.Clear();
        _bootstrapCode.Clear();
        _adminPassword.Clear();
        _adminConfirmPassword.Clear();
    }

    private static TableLayoutPanel CreateFormTable()
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 175));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return table;
    }

    private static void AddLabeledRow(TableLayoutPanel table, string labelText, Control control)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var label = new Label
        {
            Text = labelText,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 6, 8, 6)
        };
        control.Margin = new Padding(0, 4, 0, 6);
        table.Controls.Add(label, 0, row);
        table.Controls.Add(control, 1, row);
    }

    private static void AddSpanRow(TableLayoutPanel table, Control control)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(control, 0, row);
        table.SetColumnSpan(control, 2);
    }
}
