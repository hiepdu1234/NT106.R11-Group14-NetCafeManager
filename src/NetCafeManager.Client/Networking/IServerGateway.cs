using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Networking;

internal interface IServerGateway : IAsyncDisposable
{
    event Action<IServerGateway, Exception>? HeartbeatFailed;
    event Action<IServerGateway, SessionBalanceStatus>? BalanceStatusChanged;
    event Action<IServerGateway, MachineHeartbeatAck>? HeartbeatReceived;
    Task ConnectAsync(string serverIp, int port, CancellationToken cancellationToken = default,
        bool useTls = false, string? expectedCertificateSha256 = null);
    Task<NetworkMessage> SendRequestAsync(NetworkMessage request, CancellationToken cancellationToken = default);
    void StartHeartbeat(string machineName);
}
