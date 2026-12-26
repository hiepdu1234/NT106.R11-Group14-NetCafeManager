using NetCafeManager.Client.Dialogs;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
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

        async Task<TResponse> SendTransientAsync<TRequest, TResponse>(
            string messageType,
            TRequest payload,
            CancellationToken cancellationToken)
        {
            await using IServerGateway gateway = _gatewayFactory();
            await gateway.ConnectAsync(
                new ServerConnectionOptions(host, port, initialMachine, useTls, certificateSha256),
                cancellationToken);
            return await gateway.SendAsync<TRequest, TResponse>(
                messageType,
                payload,
                cancellationToken);
        }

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

        _machinePage.DeviceModeInput.SelectedItem = outcome.TargetMode;
        _machinePage.MachineNameInput.Text = outcome.MachineName;
        _machinePage.MachineKeyInput.Text = outcome.MachineKeyBase64;
        SetStatus(outcome.Message + " Đang xác thực kết nối thiết bị...", success: true);

        await HandshakeAsync();
    }
}
