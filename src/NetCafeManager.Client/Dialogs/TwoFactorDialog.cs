using System.Text.Json;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Dialogs;

/// <summary>Bật, tắt xác thực hai lớp và cấp mã khôi phục cho quản trị viên đang đăng nhập.</summary>
internal sealed class TwoFactorDialog : SecurityDialog
{
    private const int TextWidth = 460;
    private static readonly Size LayoutSize = new(520, 670);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Func<string, object, Task<JsonElement>> _send;
    private readonly Panel _host = new() { Dock = DockStyle.Fill, BackColor = Theme.Surface };
    private readonly Label _message = new()
    {
        Dock = DockStyle.Bottom,
        Height = 52,
        Padding = new Padding(24, 4, 24, 4),
        ForeColor = Theme.Error,
        BackColor = Theme.Surface,
        Font = new Font("Segoe UI", 9.5f)
    };

    internal TwoFactorDialog(Func<string, object, Task<JsonElement>> send, TwoFactorStatus status)
        : base("Xác thực hai lớp", LayoutSize)
    {
        _send = send;
        Controls.Add(_host);
        Controls.Add(_message);
        ShowStatus(status);
    }

    private void ShowStatus(TwoFactorStatus status)
    {
        if (!status.IsEnabled)
        {
            Button enable = Action("Bật xác thực hai lớp", BeginAsync, isPrimary: true);
            Show(enable,
                Heading("Đang tắt"),
                Paragraph("Khi bật, đăng nhập quản trị cần cả mật khẩu và mã 6 số trên điện thoại của bạn. Người biết mật khẩu nhưng không có điện thoại sẽ không vào được."),
                Paragraph("Cần cài sẵn một ứng dụng xác thực trên điện thoại, ví dụ Google Authenticator hoặc Microsoft Authenticator. Ứng dụng không cần mạng."),
                enable);
            return;
        }

        string left = status.RecoveryCodesLeft == 0
            ? "Bạn đã dùng hết mã khôi phục, hãy tạo bộ mới."
            : $"Bạn còn {status.RecoveryCodesLeft} mã khôi phục.";
        Button renew = Action("Tạo bộ mã khôi phục mới", ReplaceCodesAsync, isPrimary: true);
        Show(renew,
            Heading("Đang bật"),
            Paragraph($"Bật từ {status.EnabledAt?.ToLocalTime():dd/MM/yyyy HH:mm}. {left}"),
            Paragraph("Mã khôi phục dùng để đăng nhập khi mất điện thoại, mỗi mã dùng được một lần. Tạo bộ mới thì các mã cũ hết tác dụng."),
            renew,
            Action("Tắt xác thực hai lớp", DisableAsync));
    }

    private void ShowSetup(TwoFactorSetup setup)
    {
        var picture = new PictureBox
        {
            Image = QrCode.Draw(setup.Uri, 5),
            SizeMode = PictureBoxSizeMode.CenterImage,
            Height = 265,
            AccessibleName = "Mã QR",
            Margin = new Padding(0, 0, 0, 6)
        };
        picture.Disposed += (_, _) => picture.Image?.Dispose();
        TextBox key = NewTextBox("Khóa để nhập tay");
        key.ReadOnly = true;
        key.Font = new Font("Consolas", 10.5f);
        key.Text = string.Join(' ', setup.SecretBase32.Chunk(4).Select(part => new string(part)));
        TextBox code = NewTextBox("Mã 6 số trong ứng dụng");
        code.MaxLength = 7;
        Button confirm = Action("Xác nhận và bật", () => EnableAsync(code), isPrimary: true);
        Show(confirm,
            Paragraph("1. Mở ứng dụng xác thực, chọn thêm tài khoản và quét mã này."),
            picture,
            Paragraph("Không quét được thì chọn nhập khóa thiết lập và gõ khóa sau:"),
            key,
            Paragraph("2. Nhập 6 số ứng dụng đang hiện để chắc chắn đã quét đúng."),
            code,
            confirm);
        code.Focus();
    }

    private void ShowRecoveryCodes(TwoFactorRecoveryCodes codes)
    {
        string text = string.Join(Environment.NewLine, codes.Codes);
        var list = new TextBox
        {
            Text = text,
            AccessibleName = "Mã khôi phục",
            Multiline = true,
            ReadOnly = true,
            Height = 265,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Theme.Background,
            Font = new Font("Consolas", 13),
            TextAlign = HorizontalAlignment.Center,
            Margin = new Padding(0, 0, 0, 8)
        };
        Button done = NewButton("Tôi đã cất mã, đóng", isPrimary: true);
        done.Click += (_, _) => Close();
        Show(done,
            Heading("Cất các mã khôi phục"),
            Paragraph("Các mã này chỉ hiện một lần. Hãy chép ra giấy hoặc lưu ở nơi khác với máy này. Mất điện thoại mà không có mã thì phải tắt xác thực hai lớp bằng lệnh trên máy chủ."),
            list,
            Action("Sao chép", () => { Clipboard.SetText(text); return Task.CompletedTask; }),
            done);
        list.Select(0, 0);
    }

    private async Task BeginAsync()
    {
        if (Value<TwoFactorSetup>(await _send(NetworkMessageTypes.AdminTwoFactorBegin, new { })) is { } setup)
            ShowSetup(setup);
    }

    private async Task EnableAsync(TextBox code)
    {
        if (string.IsNullOrWhiteSpace(code.Text))
            throw new InvalidOperationException("Vui lòng nhập 6 số đang hiện trong ứng dụng.");
        try
        {
            ShowRecoveryCodes(Value<TwoFactorRecoveryCodes>(await _send(
                NetworkMessageTypes.AdminTwoFactorEnable,
                new SecondFactorRequest(code.Text.Trim()))));
        }
        finally
        {
            if (!code.IsDisposed) code.Clear();
        }
    }

    private async Task ReplaceCodesAsync() =>
        ShowRecoveryCodes(Value<TwoFactorRecoveryCodes>(
            await _send(NetworkMessageTypes.AdminTwoFactorNewRecoveryCodes, new { })));

    private async Task DisableAsync()
    {
        if (MessageBox.Show(this, "Tắt xác thực hai lớp? Từ lần sau chỉ cần mật khẩu là đăng nhập được.",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        ShowStatus(Value<TwoFactorStatus>(await _send(NetworkMessageTypes.AdminTwoFactorDisable, new { })));
    }

    private static T Value<T>(JsonElement data) where T : class
    {
        AdminResult<T>? result = data.Deserialize<AdminResult<T>>(JsonOptions);
        if (result is { IsSuccess: false }) throw new InvalidOperationException(result.Message);
        return result?.Value ?? throw new InvalidDataException("Server không trả dữ liệu hợp lệ.");
    }

    private Button Action(string text, Func<Task> action, bool isPrimary = false)
    {
        Button button = NewButton(text, isPrimary);
        button.Click += async (_, _) =>
        {
            if (Running) return;
            Running = true;
            _host.Enabled = false;
            _message.Text = string.Empty;
            try
            {
                await action();
            }
            catch (InvalidOperationException ex) when (ex is not ObjectDisposedException)
            {
                _message.Text = ex.Message;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                _message.Text = "Không sao chép được, hãy thử lại hoặc chép tay.";
            }
            catch (Exception ex)
            {
                Failure ??= ex;
            }

            Running = false;
            if (IsDisposed) return;
            _host.Enabled = true;
            if (Failure is not null) Close();
        };
        return button;
    }

    private void Show(Button accept, params Control[] items)
    {
        _host.SuspendLayout();
        Control[] old = [.. _host.Controls.Cast<Control>()];
        _host.Controls.Clear();
        foreach (Control control in old) control.Dispose();
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(24, 18, 24, 6), AutoScroll = true };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (Control item in items) AddItem(page, item);
        _host.Controls.Add(page);
        _host.ResumeLayout();

        // Laid out in a tall window first, then cut to what this step needs.
        ClientSize = LogicalToDeviceUnits(LayoutSize);
        int bottom = items.Max(item => item.Bottom + item.Margin.Bottom) + page.Padding.Bottom;
        ClientSize = new Size(ClientSize.Width, bottom + _message.Height);
        if (Visible) CenterToParent(); // A taller step must not end below a small screen.
        AcceptButton = accept;
    }

    private static Label Heading(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = new Font("Segoe UI", 14, FontStyle.Bold),
        ForeColor = Theme.Navy,
        Margin = new Padding(0, 0, 0, 8)
    };

    private static Label Paragraph(string text)
    {
        Label label = Hint(text);
        label.MaximumSize = new Size(TextWidth, 0);
        label.Font = new Font("Segoe UI", 9.5f);
        label.Margin = new Padding(0, 2, 0, 8);
        return label;
    }
}
