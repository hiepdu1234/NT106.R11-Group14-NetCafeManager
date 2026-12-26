using static NetCafeManager.Client.PageUi;

namespace NetCafeManager.Client.Dialogs;

/// <summary>
/// Hỏi mã xác thực hoặc mật khẩu và chỉ đóng khi Server chấp nhận, người dùng hủy hoặc mất kết nối.
/// </summary>
internal sealed class IdentityCheckDialog : SecurityDialog
{
    private readonly TextBox _input;
    private readonly Label _error = new()
    {
        AutoSize = true,
        MaximumSize = new Size(400, 0),
        ForeColor = Theme.Error,
        Font = new Font("Segoe UI", 9.5f),
        Margin = new Padding(0, 0, 0, 8)
    };
    private readonly Button _confirm = NewButton("Xác nhận", isPrimary: true);
    private readonly Func<string, Task<string?>> _verify;

    /// <param name="verify">Trả null khi xong, hoặc câu báo lỗi để người dùng nhập lại.</param>
    internal IdentityCheckDialog(
        string title,
        string prompt,
        string hint,
        bool isPassword,
        Func<string, Task<string?>> verify)
        : base(title, new Size(450, 290))
    {
        _verify = verify;
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22, 18, 22, 14), AutoScroll = true };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Label note = Hint(hint);
        note.MaximumSize = new Size(400, 0);
        _input = NewTextBox(prompt, isPassword);
        _input.MaxLength = 64;
        AddItem(page, note);
        AddField(page, prompt, _input);
        AddItem(page, _error);
        AddItem(page, _confirm);
        Button cancel = NewButton("Hủy");
        cancel.DialogResult = DialogResult.Cancel;
        AddItem(page, cancel);
        Controls.Add(page);

        AcceptButton = _confirm;
        CancelButton = cancel;
        _confirm.Click += async (_, _) => await ConfirmAsync();
        Shown += (_, _) => _input.Focus();
    }

    private async Task ConfirmAsync()
    {
        if (Running) return;
        string value = _input.UseSystemPasswordChar ? _input.Text : _input.Text.Trim();
        if (value.Length == 0)
        {
            _error.Text = "Vui lòng nhập " + (_input.UseSystemPasswordChar ? "mật khẩu." : "mã.");
            return;
        }

        Running = true;
        _confirm.Enabled = _input.Enabled = false;
        _error.Text = string.Empty;
        DialogResult result = DialogResult.None;
        try
        {
            string? problem = await _verify(value);
            if (problem is null) result = DialogResult.OK;
            else _error.Text = problem;
        }
        catch (InvalidOperationException ex) when (ex is not ObjectDisposedException)
        {
            _error.Text = ex.Message;
        }
        catch (Exception ex)
        {
            Failure ??= ex;
        }

        Running = false;
        if (IsDisposed) return;
        if (Failure is not null) result = DialogResult.Abort;
        _confirm.Enabled = _input.Enabled = true;
        _input.Clear();
        _input.Focus();
        if (result != DialogResult.None) DialogResult = result;
    }
}
