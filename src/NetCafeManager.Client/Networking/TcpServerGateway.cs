using System.Text.Json;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Networking;

// One gateway instance owns one transport. Reconnect uses a fresh instance,
// matching the current controller's lifecycle.
internal sealed class TcpServerGateway : IServerGateway
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly TcpClientAgent _agent = new();
    private int _state = (int)ConnectionState.Disconnected;
    private int _connectStarted;
    private string? _machineName;

    private bool _registrationTransportReady;
    public ConnectionState State => (ConnectionState)Volatile.Read(ref _state);
    public event EventHandler<ConnectionStateChangedEventArgs>? StateChanged;
    // Reserved for protocol support in phase 7. The current transport reads replies only.
#pragma warning disable CS0067
    public event EventHandler<ServerPushMessageEventArgs>? PushReceived;
#pragma warning restore CS0067
    public event Action<IServerGateway, Exception>? HeartbeatFailed;
    public event Action<IServerGateway, SessionBalanceStatus>? BalanceStatusChanged;
    public event Action<IServerGateway, MachineHeartbeatAck>? HeartbeatReceived;

    public TcpServerGateway()
    {
        _agent.HeartbeatFailed += OnHeartbeatFailed;
        _agent.BalanceStatusChanged += OnBalanceStatusChanged;
        _agent.HeartbeatReceived += OnHeartbeatReceived;
    }

    private void SetState(ConnectionState state)
    {
        var previous = (ConnectionState)Interlocked.Exchange(ref _state, (int)state);
        if (previous == state) return;
        var handlers = StateChanged;
        if (handlers is null) return;
        var args = new ConnectionStateChangedEventArgs(previous, state);
        foreach (EventHandler<ConnectionStateChangedEventArgs> handler in handlers.GetInvocationList())
        {
            try { handler(this, args); }
            catch (Exception) { /* Observer failures must not change transport behavior. */ }
        }
    }

    private void OnHeartbeatFailed(TcpClientAgent source, Exception error)
    {
        SetState(ConnectionState.Disconnected);
        HeartbeatFailed?.Invoke(this, error);
    }
    private void OnBalanceStatusChanged(TcpClientAgent source, SessionBalanceStatus status) => BalanceStatusChanged?.Invoke(this, status);
    private void OnHeartbeatReceived(TcpClientAgent source, MachineHeartbeatAck ack) => HeartbeatReceived?.Invoke(this, ack);

    public Task ConnectAsync(ServerConnectionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ConnectCoreAsync(options.ServerHost, options.Port, options.MachineName.Trim(),
            cancellationToken, options.UseTls, options.ExpectedCertificateSha256);
    }

    public Task ConnectAsync(string serverIp, int port, CancellationToken cancellationToken = default,
        bool useTls = false, string? expectedCertificateSha256 = null) =>
        ConnectCoreAsync(serverIp, port, null, cancellationToken, useTls, expectedCertificateSha256);

    private async Task ConnectCoreAsync(string host, int port, string? machineName,
        CancellationToken cancellationToken, bool useTls, string? expectedCertificateSha256)
    {
        ObjectDisposedException.ThrowIf(_agent.IsDisposed, this);
        if (Interlocked.CompareExchange(ref _connectStarted, 1, 0) != 0)
            throw new InvalidOperationException("Gateway đã được sử dụng. Hãy tạo Gateway mới.");
        _machineName = machineName;
        SetState(ConnectionState.Connecting);
        try
        {
            await _agent.ConnectAsync(host, port, cancellationToken, useTls, expectedCertificateSha256)
                .ConfigureAwait(false);
            await AgreeOnProtocolAsync(cancellationToken).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(_agent.IsDisposed, this);
            _registrationTransportReady = useTls ||
                (System.Net.IPAddress.TryParse(host, out var ip) &&
                 System.Net.IPAddress.IsLoopback(ip));
            SetState(ConnectionState.Connected);
        }
        catch
        {
            SetState(ConnectionState.Disconnected);
            throw;
        }
    }

    private async Task AgreeOnProtocolAsync(CancellationToken cancellationToken)
    {
        var hello = new ProtocolHelloRequest(
            ProtocolVersions.Minimum,
            ProtocolVersions.Current,
            ProtocolVersions.OfProgram(typeof(TcpServerGateway).Assembly),
            ProtocolCapabilities.All);
        NetworkMessage reply = await _agent.SendRequestAsync(
            new NetworkMessage(Guid.NewGuid().ToString("N"), NetworkMessageTypes.ProtocolHello,
                null, null, JsonSerializer.SerializeToElement(hello, JsonOptions)),
            cancellationToken).ConfigureAwait(false);
        if (reply.Type == NetworkMessageTypes.Error)
        {
            // Server cũ chưa biết lời chào: dùng giao thức không ghi phiên bản như trước.
            if (ResponseMetadata.ReadString(reply.Data, "code") == "E001") return;
            throw new InvalidOperationException(ReadError(reply));
        }

        ProtocolHelloResponse agreed = reply.Data.Deserialize<ProtocolHelloResponse>(JsonOptions)
            ?? throw new InvalidDataException("Server trả dữ liệu không hợp lệ.");
        if (!agreed.IsSuccess ||
            ProtocolVersions.Agree(agreed.Version, agreed.Version) != agreed.Version)
            throw new ProtocolVersionRejectedException(agreed.Message);
        _agent.ProtocolVersion = agreed.Version;
    }

    public async Task<NetworkMessage> SendRequestAsync(NetworkMessage request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _agent.SendRequestAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (_agent.HasTransportFailed || _agent.IsDisposed)
                SetState(ConnectionState.Disconnected);
            throw;
        }
    }

    public async Task<TResponse> SendAsync<TRequest, TResponse>(string messageType, TRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageType);
        bool registration = messageType is RegistrationMessageTypes.RequestOtp
         or RegistrationMessageTypes.VerifyOtp
         or RegistrationMessageTypes.Complete;
        bool typedRegistration = registration &&
            typeof(TResponse) == typeof(RegistrationResponse);

        if (registration && !_registrationTransportReady)
        {
            const string message = "Đăng ký qua mạng cần TLS. Hãy kiểm tra cấu hình kết nối.";
            if (typedRegistration)
                return (TResponse)(object)new RegistrationResponse(
                    false, "REGISTRATION_TLS_REQUIRED", message);
            throw new InvalidOperationException(message);
        }
        string machineName = _machineName ?? throw new InvalidOperationException(
            "Hãy kết nối bằng ServerConnectionOptions trước khi gửi yêu cầu kiểu mới.");
        var envelope = new NetworkMessage(Guid.NewGuid().ToString("N"), messageType,
            machineName, null, JsonSerializer.SerializeToElement(request, JsonOptions));
        NetworkMessage response = await SendRequestAsync(envelope, cancellationToken).ConfigureAwait(false);
        ResponseMetadata.ValidateResponse(response);
        if (response.Type == NetworkMessageTypes.Error)
        {
            // Server đang bận hoặc đang giới hạn tần suất không có nghĩa là khóa máy sai:
            // máy phải được tự kết nối lại sau.
            if (messageType is NetworkMessageTypes.MachineHandshakeBegin or NetworkMessageTypes.MachineHandshakeComplete &&
                (ResponseMetadata.ReadString(response.Data, "code") ?? response.ErrorCode)
                    is not ("RATE_LIMITED" or "SERVER_BUSY"))
                throw new MachineHandshakeRejectedException();

            string? code = ResponseMetadata.ReadString(response.Data, "code") ?? response.ErrorCode;
            if (code is TwoFactorErrorCodes.StepUpCode or TwoFactorErrorCodes.StepUpPassword)
                throw new StepUpRequiredException(
                    response.Message ?? "Thao tác này cần xác thực lại.",
                    needsCode: code == TwoFactorErrorCodes.StepUpCode);

            if (typedRegistration)
            {
                return (TResponse)(object)new RegistrationResponse(
                    false, code, "Server từ chối yêu cầu đăng ký.");
            }

            throw new InvalidOperationException(ReadError(response));
        }
        if (response.Type != NetworkMessageTypes.CommandResult)
            throw new InvalidDataException("Server trả về loại thông điệp không hợp lệ.");
        if (typedRegistration && ResponseMetadata.ReadStatus(response.Data) is null)
            throw new InvalidDataException("Phản hồi đăng ký thiếu trạng thái.");
        if (response.IsSuccess == false && ResponseMetadata.ReadStatus(response.Data) is null)
            throw new InvalidOperationException(ReadError(response));
        // Preserve typed business failures and the legacy payload for the Admin UI.
        if (typeof(TResponse) == typeof(JsonElement))
            return (TResponse)(object)response.Data.Clone();
        TResponse? value = response.Data.Deserialize<TResponse>(JsonOptions);
        return value is null ? throw new InvalidDataException("Server trả dữ liệu không hợp lệ.") : value;
    }

    private static string ReadError(NetworkMessage response)
    {
        string code = response.ErrorCode ?? "UNKNOWN";
        string message = response.Message ?? "Server đã từ chối yêu cầu.";
        if (response.Data.ValueKind == JsonValueKind.Object)
        {
            // Keep E001 handling for existing Server and UI compatibility.
            string? legacy = ResponseMetadata.ReadString(response.Data, "code");
            if (legacy == "E001") code = legacy;
            else if (response.ErrorCode is null && legacy is not null) code = legacy;
            if (response.Message is null)
                message = ResponseMetadata.ReadString(response.Data, "message") ?? message;
        }
        return code == "E001" ? "Server chưa triển khai lệnh này (E001)." : $"{message} ({code})";
    }

    public void StartHeartbeat(string machineName) => _agent.StartHeartbeat(machineName);
    public Task DisconnectAsync() => DisposeAsync().AsTask();
    public async ValueTask DisposeAsync()
    {
        _agent.HeartbeatFailed -= OnHeartbeatFailed;
        _agent.BalanceStatusChanged -= OnBalanceStatusChanged;
        _agent.HeartbeatReceived -= OnHeartbeatReceived;
        try { await _agent.DisposeAsync().ConfigureAwait(false); }
        finally { SetState(ConnectionState.Disconnected); }
    }
}
