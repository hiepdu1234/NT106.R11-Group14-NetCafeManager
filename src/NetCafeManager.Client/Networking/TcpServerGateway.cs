using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Networking;

internal sealed class TcpServerGateway : IServerGateway
{
    private readonly TcpClientAgent _agent = new();
    public event Action<IServerGateway, Exception>? HeartbeatFailed;
    public event Action<IServerGateway, SessionBalanceStatus>? BalanceStatusChanged;
    public event Action<IServerGateway, MachineHeartbeatAck>? HeartbeatReceived;

    public TcpServerGateway()
    {
        _agent.HeartbeatFailed += OnHeartbeatFailed;
        _agent.BalanceStatusChanged += OnBalanceStatusChanged;
        _agent.HeartbeatReceived += OnHeartbeatReceived;
    }

    private void OnHeartbeatFailed(TcpClientAgent source, Exception error) => HeartbeatFailed?.Invoke(this, error);
    private void OnBalanceStatusChanged(TcpClientAgent source, SessionBalanceStatus status) => BalanceStatusChanged?.Invoke(this, status);
    private void OnHeartbeatReceived(TcpClientAgent source, MachineHeartbeatAck ack) => HeartbeatReceived?.Invoke(this, ack);

    public Task ConnectAsync(string serverIp, int port, CancellationToken cancellationToken = default,
        bool useTls = false, string? expectedCertificateSha256 = null) =>
        _agent.ConnectAsync(serverIp, port, cancellationToken, useTls, expectedCertificateSha256);
    public Task<NetworkMessage> SendRequestAsync(NetworkMessage request, CancellationToken cancellationToken = default) =>
        _agent.SendRequestAsync(request, cancellationToken);
    public void StartHeartbeat(string machineName) => _agent.StartHeartbeat(machineName);
    public async ValueTask DisposeAsync()
    {
        _agent.HeartbeatFailed -= OnHeartbeatFailed;
        _agent.BalanceStatusChanged -= OnBalanceStatusChanged;
        _agent.HeartbeatReceived -= OnHeartbeatReceived;
        await _agent.DisposeAsync();
    }
}
