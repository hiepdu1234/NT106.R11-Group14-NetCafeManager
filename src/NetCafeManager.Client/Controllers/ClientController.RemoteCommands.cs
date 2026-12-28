
using System;
using System.Threading;
using System.Threading.Tasks;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    private CancellationTokenSource? _commandPollCancellation;
    private Task? _commandPollTask;
    private readonly HashSet<Guid> _confirmedRemoteCommands = [];

    private void StartCommandPolling(IServerGateway source)
    {
        // Command Polling chạy mặc định trên cả TCP thật và Mock;
        // có thể tắt tường minh qua NETCAFE_DISABLE_TCP_POLLING=1 khi chẩn đoán.
        if (Environment.GetEnvironmentVariable(
                "NETCAFE_DISABLE_TCP_POLLING") == "1")
        {
            return;
        }

        if (_isClosing ||
            !_machineVerified ||
            !ReferenceEquals(_client, source) ||
            _commandPollTask is not null)
        {
            return;
        }

        var cancellation =
            CancellationTokenSource.CreateLinkedTokenSource(
                _applicationLifetime.Token);

        _commandPollCancellation = cancellation;

        _commandPollTask = RunCommandPollingAsync(
            source,
            cancellation.Token);
    }

    private async Task RunCommandPollingAsync(
        IServerGateway source,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(
                    RemoteCommandPollDefaults.Interval,
                    cancellationToken);

                if (_isClosing ||
                    !ReferenceEquals(_client, source) ||
                    !_machineVerified ||
                    source.State != ConnectionState.Connected)
                {
                    return;
                }

                SessionResult<RemoteCommandPollResponse> result;

                try
                {
                    result = await source.SendAsync<
                        RemoteCommandPollRequest,
                        SessionResult<RemoteCommandPollResponse>>(
                        NetworkMessageTypes.MachineRemoteCommandPoll,
                        new RemoteCommandPollRequest(
                            DateTimeOffset.UtcNow),
                        cancellationToken);
                }
                catch (TimeoutException)
                    when (source.State == ConnectionState.Connected)
                {
                    // Gateway đang bận, thử ở chu kỳ tiếp theo.
                    continue;
                }

                if (cancellationToken.IsCancellationRequested ||
                    !ReferenceEquals(_client, source))
                {
                    return;
                }

                if (!result.IsSuccess ||
                    result.Value is not { } response)
                {
                    throw new InvalidOperationException(
                        "Phản hồi Command Poll không hợp lệ.");
                }

                System.Diagnostics.Debug.WriteLine(
                    "Command Poll: success");

                // Tài khoản bị khóa hoặc đổi mật khẩu: báo ngay, không chờ Heartbeat.
                if (response.SessionStatus is { } sessionStatus)
                {
                    HandleBalanceStatusChanged(source, sessionStatus);
                }

                // Chuyển xử lý kết quả về UI.
                // Không để vòng Polling chờ hộp thoại hoặc lệnh UI.
                _view.BeginInvoke(new Action(async () =>
                {
                    if (cancellationToken.IsCancellationRequested ||
                        _isClosing ||
                        !ReferenceEquals(_client, source))
                    {
                        return;
                    }

                    try
                    {
                        await ProcessRemoteCommandAsync(
                            source,
                            response.PendingCommand,
                            response.ComputerStatus,
                            response.MaintenanceReason);
                    }
                    catch (Exception)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            "Command processing failed.");
                    }
                }));
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            // Polling đã được hủy có chủ đích.
        }
        catch (Exception)
            when (cancellationToken.IsCancellationRequested)
        {
            // Gateway đang được giải phóng.
        }
        catch (Exception ex)
        {
            if (_isClosing ||
                !ReferenceEquals(_client, source))
            {
                return;
            }

            if (source.State == ConnectionState.Disconnected)
            {
                HandleHeartbeatFailure(source, ex);
            }
            else
            {
                SetStatus(
                    "Server chưa nhận yêu cầu của máy này. " +
                    "Phần mềm đang tự kiểm tra lại.",
                    error: true);
            }
        }
    }

    private async Task StopCommandPollingAsync()
    {
        var cancellation = _commandPollCancellation;
        var task = _commandPollTask;

        _commandPollCancellation = null;
        _commandPollTask = null;

        if (cancellation is null)
        {
            return;
        }

        try
        {
            cancellation.Cancel();

            if (task is not null)
            {
                await task;
            }
        }
        catch (OperationCanceledException)
        {
            // Polling đã dừng.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private void CacheRemoteCommandResult(
        Guid commandId,
        RemoteCommandResultRequest acknowledgement)
    {
        if (!_remoteCommandResults.ContainsKey(commandId))
        {
            while (_remoteCommandResultOrder.Count >= MaxCachedRemoteCommandResults &&
                   _remoteCommandResultOrder.TryDequeue(out Guid oldest))
            {
                _remoteCommandResults.Remove(oldest);
                _confirmedRemoteCommands.Remove(oldest);
            }

            _remoteCommandResultOrder.Enqueue(commandId);
        }

        _remoteCommandResults[commandId] = acknowledgement;
    }
}
