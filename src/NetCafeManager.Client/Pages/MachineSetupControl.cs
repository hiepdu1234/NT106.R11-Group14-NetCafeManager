
using System;
using System.Drawing;
using System.Windows.Forms;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class MachineSetupControl : UserControl
{
    // 1. Các thành phần nhập liệu

    internal TextBox ServerHostInput { get; } =
        NewTextBox("Địa chỉ Server");

    internal TextBox ServerPortInput { get; } =
        NewTextBox("Cổng Server");

    internal CheckBox UseTlsInput { get; } = new()
    {
        Text = "Bật TLS (bắt buộc khi chạy qua LAN)",
        AutoSize = true,
        Margin = new Padding(0, 3, 0, 10)
    };

    internal TextBox ServerCertificateInput { get; } =
        NewTextBox(
            "SHA-256 chứng thư Server (tùy chọn nếu chứng thư đã được Windows tin cậy)");

    internal ComboBox DeviceModeInput { get; } = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "Loại thiết bị",
        FormattingEnabled = true,
        Font = new Font("Segoe UI", 11),
        Margin = new Padding(0, 5, 0, 13)
    };

    internal TextBox MachineNameInput { get; } =
        NewTextBox("Tên máy");

    internal TextBox EnrollmentCodeInput { get; } =
        NewTextBox("Mã ghép máy do quản trị viên cấp");

    internal CheckBox ManualKeyInput { get; } =
        NewCheckBox("Tôi đã có khóa máy và muốn nhập tay");

    internal TextBox MachineKeyInput { get; } =
        NewTextBox("Khóa máy Base64", isPassword: true);

    // 2. Thành phần hiển thị trạng thái

    internal Label KeyStateLabel { get; } = Hint(string.Empty);

    internal Label MachineStatusLabel { get; } =
        Hint("Máy chưa được xác thực.");

    // 3. Các nút chức năng

    internal Button PairButton { get; } =
        NewButton(PairText, isPrimary: true);

    internal Button HandshakeButton { get; } =
        NewButton(
            "Lưu cấu hình và xác thực thiết bị",
            isPrimary: true);

    internal Button SetupWizardButton { get; } =
        NewButton("Thiết lập lần đầu / Ghép máy bằng mã một lần");

    internal Button BackButton { get; } =
        NewButton("Quay lại đăng nhập");

    internal Button ForgotPasswordButton { get; } =
        NewButton("Quên mật khẩu");

    // 4. Các sự kiện giao tiếp với MainForm

    public event EventHandler? PairRequested;

    public event EventHandler? HandshakeRequested;

    public event EventHandler? SetupWizardRequested;

    public event EventHandler? BackRequested;

    public event EventHandler? ForgotPasswordRequested;

    // 5. Constructor

    public MachineSetupControl()
    {
        Dock = DockStyle.Fill;

        BuildLayout();
        BindEvents();
        RefreshKeyState();
    }

    private const string PairText = "Tự tạo khóa và ghép máy";

    internal bool HasKey => !string.IsNullOrWhiteSpace(MachineKeyInput.Text);

    // Máy chưa có khóa thì việc cần làm là ghép máy, chưa phải xác thực.
    internal Button DefaultButton => HasKey ? HandshakeButton : PairButton;

    internal TextBox FirstInput =>
        HasKey || string.IsNullOrWhiteSpace(MachineNameInput.Text)
            ? MachineNameInput
            : EnrollmentCodeInput;

    private void RefreshKeyState()
    {
        KeyStateLabel.Text = HasKey
            ? "Khóa máy: đã có. Nếu Server từ chối khóa này thì nhập mã ghép mới để tạo khóa khác."
            : "Khóa máy: chưa có. Nhập mã ghép, khóa Base64 sẽ được tạo ngẫu nhiên và lưu lại, không phải gõ tay.";
        PairButton.Text = PairButton.AccessibleName =
            HasKey ? "Tạo khóa mới và ghép lại máy" : PairText;
        SetPrimary(PairButton, !HasKey);

        _manualKeyLabel.Visible = MachineKeyInput.Visible = ManualKeyInput.Checked;
        HandshakeButton.Visible = HasKey || ManualKeyInput.Checked;
    }

    // 6. Xây dựng bố cục giao diện

    private void BuildLayout()
    {
        TableLayoutPanel page = NewPage(
            "THIẾT LẬP THIẾT BỊ",
            "Cấu hình kết nối và xác thực thiết bị với Server.");

        // Việc phải làm trên máy mới đứng trước để không phải cuộn; phần kết nối thường đã điền sẵn.
        AddField(page, "Tên máy", MachineNameInput);

        EnrollmentCodeInput.CharacterCasing = CharacterCasing.Upper;
        EnrollmentCodeInput.MaxLength = 32;
        AddField(page, "Mã ghép máy", EnrollmentCodeInput);

        AddItem(page, KeyStateLabel);

        AddItem(page, PairButton);

        AddItem(page, ManualKeyInput);

        AddItem(page, _manualKeyLabel);

        AddItem(page, MachineKeyInput);

        AddItem(page, HandshakeButton);

        AddItem(page, MachineStatusLabel);

        AddField(page, "Địa chỉ Server", ServerHostInput);

        AddField(page, "Cổng Server", ServerPortInput);

        AddItem(page, UseTlsInput);

        AddField(
            page,
            "Dấu vân tay SHA-256 chứng thư Server",
            ServerCertificateInput);

        AddField(page, "Loại thiết bị", DeviceModeInput);

        AddItem(page, Hint(
            "Khóa máy được mã hóa bằng Windows DPAPI trước khi lưu trên thiết bị này."));

        AddItem(page, SetupWizardButton);

        AddItem(page, BackButton);
        AddItem(page, ForgotPasswordButton);

        Controls.Add(page);
    }

    private readonly Label _manualKeyLabel = new()
    {
        Text = "Khóa máy Base64",
        AutoSize = true,
        Font = new Font("Segoe UI", 10, FontStyle.Bold),
        ForeColor = Theme.Navy,
        Margin = new Padding(0, 3, 0, 2)
    };

    // 7. Đăng ký các sự kiện giao diện

    private void BindEvents()
    {
        MachineKeyInput.TextChanged += (_, _) => RefreshKeyState();
        ManualKeyInput.CheckedChanged += (_, _) => RefreshKeyState();

        PairButton.Click += (_, _) =>
        {
            PairRequested?.Invoke(this, EventArgs.Empty);
        };

        // Enter ở ô mã ghép luôn là ghép máy, dù nút mặc định của trang là nút khác.
        EnrollmentCodeInput.PreviewKeyDown += (_, e) => e.IsInputKey |= e.KeyCode == Keys.Enter;
        EnrollmentCodeInput.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            PairButton.PerformClick();
        };

        HandshakeButton.Click += (_, _) =>
        {
            HandshakeRequested?.Invoke(this, EventArgs.Empty);
        };

        SetupWizardButton.Click += (_, _) =>
        {
            SetupWizardRequested?.Invoke(this, EventArgs.Empty);
        };

        ForgotPasswordButton.Click += (_, _) =>
            ForgotPasswordRequested?.Invoke(this, EventArgs.Empty);

        BackButton.Click += (_, _) =>
        {
            BackRequested?.Invoke(this, EventArgs.Empty);
        };
    }
}
