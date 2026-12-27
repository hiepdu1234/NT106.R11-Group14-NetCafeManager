using NetCafeManager.Client.Dialogs;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    /// <summary>
    /// Đổi mã ghép một lần lấy khóa máy. Server tự tạo khóa ngẫu nhiên nên không ai phải gõ hay chép khóa.
    /// </summary>
    internal async Task PairMachineAsync()
    {
        if (_isClosing || _authenticated) return;
        if (!Require(_machinePage.ServerHostInput, "Vui lòng nhập địa chỉ Server.")) return;
        if (!Require(_machinePage.MachineNameInput, "Vui lòng nhập tên máy.")) return;
        if (!Require(_machinePage.EnrollmentCodeInput, "Vui lòng nhập mã ghép máy do quản trị viên cấp.")) return;

        ServerConnectionOptions options = ReadConnectionOptions(_machinePage.ServerHostInput.Text.Trim());
        SetStatus("Đang ghép máy và tạo khóa...");

        SessionResult<MachineEnrollmentCompletedDto> result;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_applicationLifetime.Token);
            timeout.CancelAfter(ClientTimeouts.ConnectAndVerify);
            result = await SendOnceAsync<CompleteMachineEnrollmentRequest, SessionResult<MachineEnrollmentCompletedDto>>(
                options,
                NetworkMessageTypes.MachineEnrollComplete,
                new CompleteMachineEnrollmentRequest(
                    options.MachineName,
                    _machinePage.EnrollmentCodeInput.Text.Trim()),
                timeout.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or
                                         IOException or System.Net.Sockets.SocketException)
        {
            if (_isClosing) return;
            if (!_machineVerified) DisplayConnection(DescribeConnectionFailure(ex));
            SetStatus(
                $"Chưa ghép được máy: Server tại {options.ServerHost}:{options.Port} không trả lời. " +
                "Hãy thử lại; nếu mã bị báo không hợp lệ thì xin mã mới.",
                error: true);
            return;
        }

        if (!result.IsSuccess || result.Value is null)
        {
            SetStatus(result.Message, error: true);
            return;
        }

        _machinePage.EnrollmentCodeInput.Clear();
        await UseIssuedKeyAsync(new SetupWizardOutcome(
            result.Value.ComputerName,
            result.Value.MachineKeyBase64,
            ToWorkstationMode(result.Value.DeviceType),
            result.Message));
    }

    private async Task UseIssuedKeyAsync(SetupWizardOutcome outcome)
    {
        _machinePage.DeviceModeInput.SelectedItem = outcome.TargetMode;
        _machinePage.MachineNameInput.Text = outcome.MachineName;
        _machinePage.MachineKeyInput.Text = outcome.MachineKeyBase64;
        SaveIssuedKey();
        SetStatus(outcome.Message + " Đang xác thực kết nối thiết bị...", success: true);

        await HandshakeAsync();
    }

    // Mã ghép chỉ dùng được một lần: phải giữ khóa ngay, kể cả khi mạng đứt trước lúc xác thực xong.
    private void SaveIssuedKey()
    {
        if (_mock is not null) return;
        try
        {
            _settings = DesktopSettings.Create(
                _machinePage.ServerHostInput.Text,
                ReadServerPort(),
                SelectedMode(),
                _machinePage.MachineNameInput.Text,
                _machinePage.MachineKeyInput.Text,
                _machinePage.UseTlsInput.Checked,
                _machinePage.ServerCertificateInput.Text);
            _settings.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Xác thực xong sẽ lưu lại lần nữa và báo lỗi nếu vẫn không ghi được.
        }
    }

    private async Task<TResponse> SendOnceAsync<TRequest, TResponse>(
        ServerConnectionOptions options,
        string messageType,
        TRequest payload,
        CancellationToken cancellationToken)
    {
        await using IServerGateway gateway = _gatewayFactory();
        await gateway.ConnectAsync(options, cancellationToken);
        return await gateway.SendAsync<TRequest, TResponse>(messageType, payload, cancellationToken);
    }

    internal async Task OpenSetupWizardAsync()
    {
        if (_isClosing || _authenticated)
        {
            return;
        }

        if (!Require(_machinePage.ServerHostInput, "Vui lòng nhập địa chỉ Server trước khi mở trình hướng dẫn thiết lập."))
        {
            return;
        }

        string host = _machinePage.ServerHostInput.Text.Trim();
        int port = ReadServerPort();
        string initialMachine = string.IsNullOrWhiteSpace(_machinePage.MachineNameInput.Text)
            ? Environment.MachineName
            : _machinePage.MachineNameInput.Text.Trim();
        bool useTls = _machinePage.UseTlsInput.Checked;
        string? certificateSha256 = _machinePage.ServerCertificateInput.Text;

        Task<TResponse> SendTransientAsync<TRequest, TResponse>(
            string messageType,
            TRequest payload,
            CancellationToken cancellationToken) =>
            SendOnceAsync<TRequest, TResponse>(
                new ServerConnectionOptions(host, port, initialMachine, useTls, certificateSha256),
                messageType,
                payload,
                cancellationToken);

        using var wizard = new SetupWizardDialog(
            initialMachine,
            loadStatus: ct => SendTransientAsync<SetupStatusRequest, SetupStatusResponse>(
                NetworkMessageTypes.SetupGetStatus,
                new SetupStatusRequest(),
                ct),
            enrollMachine: (req, ct) => SendTransientAsync<CompleteMachineEnrollmentRequest, SessionResult<MachineEnrollmentCompletedDto>>(
                NetworkMessageTypes.MachineEnrollComplete,
                req,
                ct),
            initFirstAdmin: (req, ct) => SendTransientAsync<InitializeFirstAdminRequest, AdminResult<InitializeFirstAdminResponse>>(
                NetworkMessageTypes.SetupInitializeFirstAdmin,
                req,
                ct));

        if (wizard.ShowDialog(_view) != DialogResult.OK || wizard.Outcome is not { } outcome)
        {
            return;
        }

        await UseIssuedKeyAsync(outcome);
    }
}
