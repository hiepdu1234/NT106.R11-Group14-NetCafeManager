
using System;
using System.Drawing;
using System.Windows.Forms;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Pages;

internal sealed class ForgotPasswordControl : UserControl
{
    // 1. Các thành phần nhập liệu

    internal TextBox IdentifierInput { get; } =
        NewTextBox("Tên đăng nhập hoặc email đã đăng ký");

    internal ComboBox RecoveryRoleInput { get; } = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "Vai trò tài khoản khôi phục",
        FormattingEnabled = true,
        Font = new Font("Segoe UI", 11),
        Margin = new Padding(0, 5, 0, 13)
    };

    // 2. Các nút chức năng

    internal Button RequestOtpButton { get; } =
        NewButton("Yêu cầu mã OTP", isPrimary: true);

    internal Button PreviewOtpButton { get; } =
        NewButton("Xem trước giao diện nhập OTP");

    internal Button BackButton { get; } =
        NewButton("Quay lại");

    // 3. Các sự kiện giao tiếp với MainForm

    public event EventHandler? RequestOtpRequested;

    public event EventHandler? PreviewOtpRequested;

    public event EventHandler? BackRequested;

    // 4. Constructor

    public ForgotPasswordControl()
    {
        Dock = DockStyle.Fill;

        BuildLayout();
        BindEvents();
    }

    // 5. Xây dựng bố cục giao diện

    private void BuildLayout()
    {
        TableLayoutPanel page = NewPage(
            "QUÊN MẬT KHẨU",
            "Nhập thông tin tài khoản để yêu cầu mã OTP.");

        AddField(
            page,
            "Tên đăng nhập hoặc email",
            IdentifierInput);

        AddField(
            page,
            "Vai trò tài khoản",
            RecoveryRoleInput);

        AddItem(page, Hint(
            "Mã xác nhận sẽ được gửi về email đăng ký nếu thông tin hợp lệ."));

        AddItem(page, RequestOtpButton);

        AddItem(page, PreviewOtpButton);

        AddItem(page, BackButton);

        Controls.Add(page);
    }

    // 6. Đăng ký sự kiện giao diện

    private void BindEvents()
    {
        RequestOtpButton.Click += (_, _) =>
        {
            RequestOtpRequested?.Invoke(
                this, EventArgs.Empty);
        };

        PreviewOtpButton.Click += (_, _) =>
        {
            PreviewOtpRequested?.Invoke(
                this, EventArgs.Empty);
        };

        BackButton.Click += (_, _) =>
        {
            BackRequested?.Invoke(
                this, EventArgs.Empty);
        };
    }
}
