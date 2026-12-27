using System.Text.Json;
using NetCafeManager.Client.Dialogs;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    private const string CodeHint =
        "Nhập 6 số đang hiện trong ứng dụng xác thực trên điện thoại. Mất điện thoại thì nhập một mã khôi phục.";
    private static readonly JsonSerializerOptions TwoFactorJson = new(JsonSerializerDefaults.Web);
    private readonly List<SecurityDialog> _securityDialogs = [];
    private string _adminWelcome = string.Empty;

    // Hộp thoại đang mở trên cùng làm chủ, để hộp hỏi mã không nằm khuất phía sau.
    private Form TopWindow() =>
        Application.OpenForms.Cast<Form>().LastOrDefault(form => form.Modal && form.Visible) ?? _view;

    /// <summary>True khi Server chấp nhận, false khi người dùng hủy; lỗi mạng được ném lại.</summary>
    private bool ShowSecurityDialog(SecurityDialog dialog)
    {
        Form owner = TopWindow();
        _securityDialogs.Add(dialog);
        try
        {
            return dialog.ShowAbove(owner) == DialogResult.OK;
        }
        finally
        {
            _securityDialogs.Remove(dialog);
        }
    }

    // Kết nối vừa bị thay: mã hoặc mật khẩu nhập thêm sẽ không còn tới đúng chỗ.
    private void CloseSecurityDialogs()
    {
        foreach (SecurityDialog dialog in _securityDialogs.AsEnumerable().Reverse().ToArray())
            dialog.Abandon("Mất kết nối tới Server nên chưa xác thực được. Hãy đăng nhập lại.");
    }

    /// <summary>Trả null khi người dùng hủy; khi đó Server đã được báo và quên lần đăng nhập này.</summary>
    private async Task<LoginResponse?> AskSecondFactorAsync(IServerGateway source, string username)
    {
        LoginResponse? answer = null;
        using (var dialog = new IdentityCheckDialog(
            "Xác thực hai lớp",
            $"Mã xác thực của {username}",
            CodeHint,
            isPassword: false,
            async code =>
            {
                using var timeout = new CancellationTokenSource(ClientTimeouts.UserAction);
                LoginResponse reply = await SendResultOnClientAsync<LoginResponse, SecondFactorRequest>(
                    source,
                    NetworkMessageTypes.AuthLoginSecondFactor,
                    new SecondFactorRequest(code),
                    timeout.Token);
                if (reply.ErrorCode is TwoFactorErrorCodes.CodeInvalid or TwoFactorErrorCodes.CodeAlreadyUsed)
                    return reply.Message;
                answer = reply;
                return null;
            }))
        {
            if (ShowSecurityDialog(dialog)) return answer;
        }

        if (ReferenceEquals(_client, source) && CanOpenLogin)
        {
            using var timeout = new CancellationTokenSource(ClientTimeouts.UserAction);
            await SendOnClientAsync(source, NetworkMessageTypes.AuthLogout, new { }, timeout.Token);
            SetStatus("Đã hủy đăng nhập.");
        }
        return null;
    }

    private Task StepUpAsync(StepUpRequiredException required, CancellationToken cancellationToken)
    {
        using var dialog = new IdentityCheckDialog(
            "Xác thực lại",
            required.NeedsCode ? "Mã xác thực" : "Mật khẩu của bạn",
            "Đây là thao tác nguy hiểm nên Server cần biết chắc bạn đang ngồi ở máy. Sau đó 5 phút không phải nhập lại." +
                (required.NeedsCode ? " " + CodeHint : string.Empty),
            isPassword: !required.NeedsCode,
            async proof =>
            {
                JsonElement reply = await SendAdminOnceAsync(
                    NetworkMessageTypes.AuthStepUp,
                    new StepUpRequest(proof),
                    cancellationToken);
                StepUpResponse result = reply.Deserialize<StepUpResponse>(TwoFactorJson)
                    ?? throw new InvalidDataException("Server trả dữ liệu không hợp lệ.");
                return result.IsSuccess ? null : result.Message;
            });
        return ShowSecurityDialog(dialog)
            ? Task.CompletedTask
            : throw new InvalidOperationException("Đã hủy vì chưa xác thực lại. Server chưa thực hiện thao tác nào.");
    }

    internal async Task OpenTwoFactorAsync()
    {
        TwoFactorStatus status = await ReadTwoFactorStatusAsync();
        using (var dialog = new TwoFactorDialog(
            (type, payload) => SendAdminAsync(type, payload, CancellationToken.None),
            status))
        {
            ShowSecurityDialog(dialog);
        }
        await ShowTwoFactorNoteAsync();
    }

    private async Task<TwoFactorStatus> ReadTwoFactorStatusAsync() =>
        (await SendAdminOnceAsync(NetworkMessageTypes.AdminTwoFactorStatus, new { }, CancellationToken.None))
        .Deserialize<TwoFactorStatus>(TwoFactorJson)
        ?? throw new InvalidDataException("Server trả dữ liệu không hợp lệ.");

    // Chỉ là lời nhắc trên trang quản trị, nên không được làm hỏng việc đăng nhập.
    private async Task ShowTwoFactorNoteAsync()
    {
        string welcome = _adminWelcome;
        try
        {
            TwoFactorStatus status = await ReadTwoFactorStatusAsync();
            if (!_authenticated || welcome != _adminWelcome) return;
            _adminPage.WelcomeLabel.Text = welcome + (status switch
            {
                { IsEnabled: false } => " Tài khoản chưa bật xác thực hai lớp.",
                { RecoveryCodesLeft: <= 2 } => $" Xác thực hai lớp đang bật, chỉ còn {status.RecoveryCodesLeft} mã khôi phục.",
                _ => " Xác thực hai lớp đang bật."
            });
        }
        catch (Exception)
        {
            // Server cũ, chế độ Mock, hoặc vừa mất kết nối (luồng kết nối lại tự xử lý).
        }
    }
}
