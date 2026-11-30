using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Networking;

public interface IServerGateway : IAsyncDisposable
{
    ConnectionState State { get; }
    event EventHandler<ConnectionStateChangedEventArgs>? StateChanged;
    event EventHandler<ServerPushMessageEventArgs>? PushReceived;

    Task ConnectAsync(ServerConnectionOptions options, CancellationToken cancellationToken);
    Task<TResponse> SendAsync<TRequest, TResponse>(string messageType, TRequest request,
        CancellationToken cancellationToken);
    Task DisconnectAsync();

    // Compatibility with the current controller and heartbeat protocol.
    event Action<IServerGateway, Exception>? HeartbeatFailed;
    event Action<IServerGateway, SessionBalanceStatus>? BalanceStatusChanged;
    event Action<IServerGateway, MachineHeartbeatAck>? HeartbeatReceived;
    Task ConnectAsync(string serverIp, int port, CancellationToken cancellationToken = default,
        bool useTls = false, string? expectedCertificateSha256 = null);
    Task<NetworkMessage> SendRequestAsync(NetworkMessage request, CancellationToken cancellationToken = default);
    void StartHeartbeat(string machineName);
}
