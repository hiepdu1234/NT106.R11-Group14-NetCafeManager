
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

    internal TextBox MachineKeyInput { get; } =
        NewTextBox("Khóa máy Base64", isPassword: true);

    // 2. Thành phần hiển thị trạng thái

    internal Label MachineStatusLabel { get; } =
        Hint("Máy chưa được xác thực.");

    // 3. Các nút chức năng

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
    }

    // 6. Xây dựng bố cục giao diện

    private void BuildLayout()
    {
        TableLayoutPanel page = NewPage(
            "THIẾT LẬP THIẾT BỊ",
            "Cấu hình kết nối và xác thực thiết bị với Server.");

        AddField(page, "Loại thiết bị", DeviceModeInput);

        AddField(page, "Địa chỉ Server", ServerHostInput);

        AddField(page, "Cổng Server", ServerPortInput);

        AddItem(page, UseTlsInput);

        AddField(
            page,
            "Dấu vân tay SHA-256 chứng thư Server",
            ServerCertificateInput);

        AddField(page, "Tên máy", MachineNameInput);

        AddField(page, "Khóa máy Base64", MachineKeyInput);

        AddItem(page, Hint(
            "Khóa máy được mã hóa bằng Windows DPAPI trước khi lưu trên thiết bị này."));

        AddItem(page, HandshakeButton);

        AddItem(page, SetupWizardButton);

        AddItem(page, MachineStatusLabel);

        AddItem(page, BackButton);
        AddItem(page, ForgotPasswordButton);

        Controls.Add(page);
    }

    // 7. Đăng ký các sự kiện giao diện

    private void BindEvents()
    {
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
