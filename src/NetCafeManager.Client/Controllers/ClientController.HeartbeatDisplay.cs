using System;
using System.Diagnostics;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    // Timer chạy trên luồng giao diện. TcpClientAgent vẫn phụ trách gửi heartbeat.
    private readonly System.Windows.Forms.Timer _heartbeatDisplayTimer =
        new() { Interval = 1000 };

    private readonly Stopwatch _sinceHeartbeat = new();
    private ConnectionDisplayState _lastHeartbeatLabel = ConnectionDisplayState.MachineVerified;

    // Gọi một lần ở cuối Initialize().
    private void InitializeHeartbeatDisplay()
    {
        _heartbeatDisplayTimer.Tick += (_, _) => RefreshHeartbeatDisplay();
        _view.Disposed += (_, _) => _heartbeatDisplayTimer.Dispose();
    }

    // Gọi ngay trước return completed.Value trong ConnectAndHandshakeAsync().
    private void StartHeartbeatDisplay()
    {
        // Dùng thời điểm xác thực máy làm mốc ban đầu khi chưa có phản hồi đầu tiên.
        _lastHeartbeatLabel = ConnectionDisplayState.MachineVerified;
        _sinceHeartbeat.Restart();
        _heartbeatDisplayTimer.Start();
    }

    // Gọi trong ResetConnectionAsync() sau khi đã kiểm tra expectedClient.
    private void StopHeartbeatDisplay()
    {
        _heartbeatDisplayTimer.Stop();
        _sinceHeartbeat.Reset();
    }

    // Gọi ở đầu ProcessHeartbeatAcknowledgementAsync() trên luồng giao diện.
    private void RecordHeartbeatAcknowledgement(IServerGateway source)
    {
        if (_isClosing || !ReferenceEquals(_client, source) || !_sinceHeartbeat.IsRunning)
        {
            return;
        }

        _sinceHeartbeat.Restart();
        RefreshHeartbeatDisplay();
    }

    private void RefreshHeartbeatDisplay()
    {
        // Ưu tiên trạng thái thật của TCP khi mất kết nối hoặc đang kết nối lại.
        if (_isClosing || !_machineVerified || !_sinceHeartbeat.IsRunning ||
            _connectionState != ConnectionState.Connected ||
            _client?.State != ConnectionState.Connected)
        {
            return;
        }

        var next = GetHeartbeatDisplayState(_sinceHeartbeat.Elapsed);
        if (next == _lastHeartbeatLabel)
        {
            return;
        }

        _lastHeartbeatLabel = next;
        DisplayConnection(next);
    }

    // Chỉ chọn nhãn hiển thị. Việc khôi phục kết nối vẫn do controller xử lý.
    private static ConnectionDisplayState GetHeartbeatDisplayState(TimeSpan elapsed)
    {
        if (elapsed > HeartbeatDefaults.EffectiveTimeout)
        {
            return ConnectionDisplayState.Lost;
        }

        if (elapsed > HeartbeatDefaults.SuspectAfter)
        {
            return ConnectionDisplayState.AwaitingHeartbeat;
        }

        return ConnectionDisplayState.MachineVerified;
    }
}
