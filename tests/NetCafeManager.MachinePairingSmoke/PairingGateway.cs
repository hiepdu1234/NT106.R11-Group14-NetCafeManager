using NetCafeManager.Shared.Administration;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

/// <summary>What the pretend server does with the next pairing.</summary>
internal enum Pairing { Accept, RejectCode, Unreachable, BreakAfterKey }

/// <summary>The mock server of the client, with the ways a pairing can go wrong on top.</summary>
internal sealed class PairingGateway(MockScenario scenario, Func<Pairing> mode, List<CompleteMachineEnrollmentRequest> codes) : IServerGateway
{
    private readonly MockServerGateway _inner = new(scenario);

    public ConnectionState State => _inner.State;

    public event EventHandler<ConnectionStateChangedEventArgs>? StateChanged { add => _inner.StateChanged += value; remove => _inner.StateChanged -= value; }
    public event EventHandler<ServerPushMessageEventArgs>? PushReceived { add => _inner.PushReceived += value; remove => _inner.PushReceived -= value; }
    public event Action<IServerGateway, Exception>? HeartbeatFailed { add => _inner.HeartbeatFailed += value; remove => _inner.HeartbeatFailed -= value; }
    public event Action<IServerGateway, SessionBalanceStatus>? BalanceStatusChanged { add => _inner.BalanceStatusChanged += value; remove => _inner.BalanceStatusChanged -= value; }
    public event Action<IServerGateway, MachineHeartbeatAck>? HeartbeatReceived { add => _inner.HeartbeatReceived += value; remove => _inner.HeartbeatReceived -= value; }

    public Task ConnectAsync(ServerConnectionOptions options, CancellationToken cancellationToken) =>
        mode() == Pairing.Unreachable
            ? throw new IOException("unreachable")
            : _inner.ConnectAsync(options, cancellationToken);

    public Task<TResponse> SendAsync<TRequest, TResponse>(string messageType, TRequest request, CancellationToken cancellationToken)
    {
        if (request is CompleteMachineEnrollmentRequest enrollment)
        {
            codes.Add(enrollment);
            if (mode() == Pairing.RejectCode)
                return Task.FromResult((TResponse)(object)SessionResult<MachineEnrollmentCompletedDto>.Failure("ENROLLMENT_INVALID_OR_EXPIRED", "Mã ghép nối không hợp lệ."));
        }
        if (messageType == NetworkMessageTypes.MachineHandshakeBegin && mode() == Pairing.BreakAfterKey)
            throw new IOException("connection lost");
        return _inner.SendAsync<TRequest, TResponse>(messageType, request, cancellationToken);
    }

    public Task DisconnectAsync() => _inner.DisconnectAsync();
    public Task ConnectAsync(string serverIp, int port, CancellationToken cancellationToken = default, bool useTls = false, string? expectedCertificateSha256 = null) =>
        _inner.ConnectAsync(serverIp, port, cancellationToken, useTls, expectedCertificateSha256);
    public Task<NetworkMessage> SendRequestAsync(NetworkMessage request, CancellationToken cancellationToken = default) => _inner.SendRequestAsync(request, cancellationToken);
    public void StartHeartbeat(string machineName) => _inner.StartHeartbeat(machineName);
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
