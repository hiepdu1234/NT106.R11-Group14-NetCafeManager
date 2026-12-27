using System.Text.Json;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Monitoring;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Monitoring;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Networking;

public sealed class MachineTcpHandler
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly MachineHandshakeService _handshakes;
    private readonly MachineHeartbeatService _heartbeats;
    private readonly SessionTcpHandler? _sessions;
    private readonly IRemoteCommandDispatcher? _remoteCommands;
    private readonly ProcessMonitoringService? _processMonitoring;
    private readonly TimeProvider _clock;

    public MachineTcpHandler(
        MachineHandshakeService handshakes,
        MachineHeartbeatService heartbeats,
        SessionTcpHandler? sessions = null,
        IRemoteCommandDispatcher? remoteCommands = null,
        TimeProvider? timeProvider = null,
        ProcessMonitoringService? processMonitoring = null)
    {
        _handshakes = handshakes
            ?? throw new ArgumentNullException(nameof(handshakes));
        _heartbeats = heartbeats
            ?? throw new ArgumentNullException(nameof(heartbeats));
        _sessions = sessions;
        _remoteCommands = remoteCommands;
        _processMonitoring = processMonitoring;
        _clock = timeProvider ?? TimeProvider.System;
    }

    public async Task<NetworkMessage?> HandleAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        string? remoteIpAddress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        return request.Type switch
        {
            NetworkMessageTypes.MachineHandshakeBegin =>
                await BeginAsync(request, context, cancellationToken),
            NetworkMessageTypes.MachineHandshakeComplete =>
                await CompleteAsync(
                    request,
                    context,
                    remoteIpAddress,
                    cancellationToken),
            NetworkMessageTypes.MachineHeartbeat =>
                await HeartbeatAsync(request, context, cancellationToken),
            NetworkMessageTypes.MachineRemoteCommandPoll =>
                await RemoteCommandPollAsync(request, context, cancellationToken),
            NetworkMessageTypes.MachineRemoteCommandResult =>
                await RemoteCommandResultAsync(request, context, cancellationToken),
            NetworkMessageTypes.MachineProcessReport =>
                await ProcessReportAsync(request, context, cancellationToken),
            _ => null
        };
    }

    private async Task<NetworkMessage> BeginAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (context.VerifiedMachine is not null)
        {
            return NetworkResponseFactory.Error(
                request,
                "MACHINE_ALREADY_VERIFIED",
                "Máy trạm đã được xác thực trên kết nối này.");
        }

        MachineHandshakeBeginRequest? payload;
        try
        {
            payload = request.Data.Deserialize<MachineHandshakeBeginRequest>(
                JsonOptions);
        }
        catch (JsonException)
        {
            return InvalidRequest(request);
        }

        if (payload is null)
        {
            return InvalidRequest(request);
        }

        SessionResult<MachineHandshakeChallenge> result =
            await _handshakes.BeginAsync(
                payload.MachineName,
                cancellationToken);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> CompleteAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        string? remoteIpAddress,
        CancellationToken cancellationToken)
    {
        if (context.VerifiedMachine is not null)
        {
            return NetworkResponseFactory.Error(
                request,
                "MACHINE_ALREADY_VERIFIED",
                "Máy trạm đã được xác thực trên kết nối này.");
        }

        MachineHandshakeCompleteRequest? payload;
        try
        {
            payload = request.Data.Deserialize<MachineHandshakeCompleteRequest>(
                JsonOptions);
        }
        catch (JsonException)
        {
            return InvalidRequest(request);
        }

        if (payload is null || payload.ChallengeId == Guid.Empty)
        {
            return InvalidRequest(request);
        }

        SessionResult<VerifiedMachine> result =
            await _handshakes.CompleteAsync(
                payload.ChallengeId,
                payload.ProofBase64,
                remoteIpAddress,
                cancellationToken,
                context.ProgramVersion);
        if (result.IsSuccess && result.Value is not null)
        {
            context.SetVerifiedMachine(
                result.Value,
                result.Value.VerifiedAt);
        }

        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> HeartbeatAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (context.VerifiedMachine is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "HEARTBEAT_MACHINE_REQUIRED",
                "Máy trạm phải hoàn tất handshake trước khi gửi heartbeat.");
        }

        MachineHeartbeatRequest? payload;
        try
        {
            payload = request.Data.Deserialize<MachineHeartbeatRequest>(
                JsonOptions);
        }
        catch (JsonException)
        {
            return InvalidRequest(request);
        }

        if (payload is null)
        {
            return InvalidRequest(request);
        }

        SessionResult<MachineHeartbeatAck> result =
            await _heartbeats.RecordAsync(
                context.VerifiedMachine,
                cancellationToken);
        if (result.IsSuccess && result.Value is not null)
        {
            context.MarkHeartbeat(result.Value.ReceivedAt);

            // The key was checked again just now. Without this a machine that stays on for
            // more than eight hours would be cut off in the middle of a session.
            VerifiedMachine machine = context.VerifiedMachine;
            context.VerifiedMachine = machine with
            {
                VerifiedAt = result.Value.ReceivedAt,
                ExpiresAt = result.Value.ReceivedAt + (machine.ExpiresAt - machine.VerifiedAt)
            };
            if (_sessions is not null)
            {
                SessionBalanceStatus? balance =
                    await _sessions.EvaluateBalanceOnHeartbeatAsync(
                        context,
                        cancellationToken);
                if (balance is not null)
                {
                    result = SessionResult<MachineHeartbeatAck>.Success(
                        result.Value with { BalanceStatus = balance },
                        result.Message);
                }
            }

            if (_remoteCommands is not null)
            {
                PendingRemoteCommand? command =
                    await _remoteCommands.TakePendingAsync(
                        context.VerifiedMachine,
                        cancellationToken);
                result = SessionResult<MachineHeartbeatAck>.Success(
                    result.Value! with { PendingCommand = command },
                    result.Message);
            }
        }

        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> RemoteCommandPollAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (context.VerifiedMachine is not { } machine || _remoteCommands is null)
            return NetworkResponseFactory.Error(request, "COMMAND_MACHINE_REQUIRED",
                "Machine handshake is required before polling commands.");
        if (context.HeartbeatTimedOut || machine.ExpiresAt <= _clock.GetUtcNow())
            return NetworkResponseFactory.Error(request, "COMMAND_VERIFICATION_EXPIRED",
                "Machine verification has expired. Reconnect and authenticate the machine.");

        try
        {
            if (request.Data.ValueKind != JsonValueKind.Object ||
                request.Data.Deserialize<RemoteCommandPollRequest>(JsonOptions) is null)
                return InvalidRequest(request);
        }
        catch (JsonException) { return InvalidRequest(request); }

        // Identity comes only from the handshake context, never machineId in
        // the envelope or the client's timestamp. Do not mark a heartbeat here.
        SessionResult<RemoteCommandPollResponse> result =
            await _remoteCommands.PollAsync(machine, cancellationToken);
        if (result.Value is { } response && context.DescribeRevocation() is { } revoked)
        {
            // Not cleared here: a client that ignores the field still learns it by heartbeat.
            result = SessionResult<RemoteCommandPollResponse>.Success(
                response with { SessionStatus = revoked },
                result.Message);
        }

        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> RemoteCommandResultAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (context.VerifiedMachine is null || _remoteCommands is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "COMMAND_MACHINE_REQUIRED",
                "Máy trạm phải hoàn tất handshake trước khi trả kết quả lệnh.");
        }

        if (context.HeartbeatTimedOut || context.VerifiedMachine.ExpiresAt <= _clock.GetUtcNow())
            return NetworkResponseFactory.Error(request, "COMMAND_VERIFICATION_EXPIRED",
                "Machine verification has expired. Reconnect and authenticate the machine.");

        RemoteCommandResultRequest? payload;
        try
        {
            payload = request.Data.Deserialize<RemoteCommandResultRequest>(
                JsonOptions);
        }
        catch (JsonException)
        {
            return InvalidRequest(request);
        }

        if (payload is null)
        {
            return InvalidRequest(request);
        }

        SessionResult<RemoteCommandSummary> result =
            await _remoteCommands.CompleteAsync(
                context.VerifiedMachine,
                payload,
                cancellationToken);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> ProcessReportAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (context.VerifiedMachine is not { } machine || _processMonitoring is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "PROCESS_MACHINE_REQUIRED",
                "Máy trạm phải hoàn tất handshake trước khi gửi danh sách tiến trình.");
        }

        if (context.HeartbeatTimedOut || machine.ExpiresAt <= _clock.GetUtcNow())
        {
            return NetworkResponseFactory.Error(
                request,
                "PROCESS_VERIFICATION_EXPIRED",
                "Xác thực máy trạm đã hết hạn. Vui lòng kết nối lại.");
        }

        ProcessReportRequest? payload;
        try
        {
            if (request.Data.ValueKind != JsonValueKind.Object)
            {
                return InvalidRequest(request);
            }

            payload = request.Data.Deserialize<ProcessReportRequest>(JsonOptions);
        }
        catch (JsonException)
        {
            return InvalidRequest(request);
        }

        if (payload is null || payload.Processes is null)
        {
            return InvalidRequest(request);
        }

        SessionResult<ProcessReportResponse> result =
            await _processMonitoring.ReportProcessesAsync(
                machine,
                context.User,
                payload,
                cancellationToken);
        return NetworkResponseFactory.Result(request, result);
    }

    /// <summary>
    /// Stores that the machine is online. Needed when an older connection of the same machine
    /// was cleaned up around this handshake; a heartbeat already restores exactly this state.
    /// </summary>
    internal Task ConfirmConnectedAsync(
        TcpConnectionContext context,
        CancellationToken cancellationToken = default) =>
        context.VerifiedMachine is { } machine
            ? _heartbeats.RecordAsync(machine, cancellationToken)
            : Task.CompletedTask;

    public Task MarkDisconnectedAsync(
        TcpConnectionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.VerifiedMachine is null)
        {
            return Task.CompletedTask;
        }

        _processMonitoring?.ClearMachineSnapshot(context.VerifiedMachine.ComputerId);
        return _heartbeats.MarkDisconnectedAsync(
                context.VerifiedMachine,
                cancellationToken);
    }

    private static NetworkMessage InvalidRequest(NetworkMessage request) =>
        NetworkResponseFactory.Error(
            request,
            "MACHINE_INVALID_REQUEST",
            "Dữ liệu xác thực máy trạm không hợp lệ.");
}
