using System.Security.Cryptography;
using System.Text.Json;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Customers;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Networking;

// One scenario per application process; one gateway per connection lifecycle.
// No socket, SMTP, database, production configuration or remote commands.
internal sealed class MockScenario(string name)
{
    internal string Name { get; } = name;
    internal byte[] Key { get; } = RandomNumberGenerator.GetBytes(32);
    internal string KeyBase64 => Convert.ToBase64String(Key);
    private int _faultUsed;
    internal bool TakeFault(string scenario) => Name == scenario &&
        Interlocked.CompareExchange(ref _faultUsed, 1, 0) == 0;
    internal static bool IsKnown(string name) => name is "normal" or "reject" or "inventory" or "timeout" or "lost" or "tls";
}

internal sealed class MockServerGateway(MockScenario scenario) : IServerGateway
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Guid CustomerId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid AdminId = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private int _state = (int)ConnectionState.Disconnected;
    private bool _started, _disposed, _verified;
    private string _machine = "MOCK-PC";
    private MachineHandshakeChallenge? _challenge;
    private UserRole? _role;
    private UsageSessionSummary? _session;
    private Task? _heartbeat;
    private DateTimeOffset? _loggedInAt;
    public ConnectionState State => (ConnectionState)Volatile.Read(ref _state);
    public event EventHandler<ConnectionStateChangedEventArgs>? StateChanged;
    public event EventHandler<ServerPushMessageEventArgs>? PushReceived;
    public event Action<IServerGateway, Exception>? HeartbeatFailed;
    public event Action<IServerGateway, SessionBalanceStatus>? BalanceStatusChanged;
    public event Action<IServerGateway, MachineHeartbeatAck>? HeartbeatReceived;

    private void SetState(ConnectionState state)
    {
        var previous = (ConnectionState)Interlocked.Exchange(ref _state, (int)state);
        if (previous != state) StateChanged?.Invoke(this, new(previous, state));
    }

    public async Task ConnectAsync(ServerConnectionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) throw new InvalidOperationException("Mock Gateway chỉ dùng cho một kết nối.");
            _started = true;
            _machine = options.MachineName;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        SetState(ConnectionState.Connecting);
        try
        {
            await Task.Delay(350, linked.Token).ConfigureAwait(false);
            if (scenario.TakeFault("tls"))
                throw new ServerCertificateRejectedException(new System.Security.Authentication.AuthenticationException("Mock TLS"));
            linked.Token.ThrowIfCancellationRequested();
            SetState(ConnectionState.Connected);
        }
        catch { SetState(ConnectionState.Disconnected); throw; }
    }

    public Task ConnectAsync(string serverIp, int port, CancellationToken cancellationToken = default,
        bool useTls = false, string? expectedCertificateSha256 = null) =>
        ConnectAsync(new(serverIp, port, "MOCK-PC", useTls, expectedCertificateSha256), cancellationToken);

    public async Task<TResponse> SendAsync<TRequest,TResponse>(string messageType, TRequest request,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        linked.Token.ThrowIfCancellationRequested();
        if (State != ConnectionState.Connected) throw new IOException("Mock Gateway mất kết nối.");
        await Task.Delay(350, linked.Token).ConfigureAwait(false);
        if (messageType == NetworkMessageTypes.AdminInventoryList && scenario.TakeFault("timeout"))
        {
            await Task.Delay(1500, linked.Token).ConfigureAwait(false);
            throw new TimeoutException("Mock: quá thời gian tải tab Kho.");
        }
        lock (_gate)
        {
            linked.Token.ThrowIfCancellationRequested();
            if (State != ConnectionState.Connected) throw new IOException("Mock Gateway mất kết nối.");
            JsonElement input = JsonSerializer.SerializeToElement(request, JsonOptions);
            object result = Dispatch(messageType, input);
            JsonElement data = JsonSerializer.SerializeToElement(result, JsonOptions);
            if (typeof(TResponse) == typeof(JsonElement)) return (TResponse)(object)data;
            TResponse? value = data.Deserialize<TResponse>(JsonOptions);
            return value is null ? throw new InvalidDataException("Mock response không hợp lệ.") : value;
        }
    }

    public async Task<NetworkMessage> SendRequestAsync(NetworkMessage request, CancellationToken cancellationToken = default)
    {
        JsonElement result = await SendAsync<JsonElement, JsonElement>(request.Type, request.Data, cancellationToken).ConfigureAwait(false);
        return ResponseMetadata.WithResult(new NetworkMessage(Guid.NewGuid().ToString("N"),
            NetworkMessageTypes.CommandResult, _machine, request.Id, result), request.Type);
    }

    private static T Read<T>(JsonElement data) where T : class => data.Deserialize<T>(JsonOptions)
        ?? throw new InvalidDataException("Mock request không hợp lệ.");

    private object Dispatch(string type, JsonElement data)
    {
        var now = DateTimeOffset.UtcNow;
        switch (type)
        {
            case NetworkMessageTypes.MachineHandshakeBegin:
                if (scenario.TakeFault("reject")) throw new MachineHandshakeRejectedException();
                var begin = Read<MachineHandshakeBeginRequest>(data);
                _verified = false; _role = null; _session = null; _loggedInAt = null;
                _challenge = new(Guid.NewGuid(), begin.MachineName, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), now.AddMinutes(1));
                return SessionResult<MachineHandshakeChallenge>.Success(_challenge, "Mock challenge");
            case NetworkMessageTypes.MachineHandshakeComplete:
                var complete = Read<MachineHandshakeCompleteRequest>(data);
                var challenge = _challenge; _challenge = null;
                if (challenge is null || complete.ChallengeId != challenge.ChallengeId || challenge.ExpiresAt <= now ||
                    !MachineHandshakeProof.VerifyBase64(scenario.Key, challenge, complete.ProofBase64))
                    throw new MachineHandshakeRejectedException();
                _verified = true; _machine = challenge.MachineName;
                return SessionResult<VerifiedMachine>.Success(new(1, _machine, now, now.AddHours(1)), "Mock xác thực máy thành công.");
            case NetworkMessageTypes.AuthForgotPassword:
            case NetworkMessageTypes.AuthVerifyOtp:
            case NetworkMessageTypes.AuthResetPassword:
                return PasswordResetResponse.Failure("MOCK_UNSUPPORTED", "Mock không gửi email hoặc đặt lại mật khẩu thật. Kiểm thử chức năng này bằng TCP demo.");
        }
        if (!_verified) throw new InvalidOperationException("Mock: máy chưa xác thực.");
        if (type == NetworkMessageTypes.MachineRemoteCommandPoll)
        {
            return SessionResult<RemoteCommandPollResponse>.Success(
                new RemoteCommandPollResponse(
                    PendingCommand: null,
                    ComputerStatus: ComputerStatuses.Available),
                "Mock: không có lệnh đang chờ.");
        }
        switch (type)
        {
            case NetworkMessageTypes.AuthLogin:
                var login = Read<LoginRequest>(data);
                if (_role is not null || login.Password != "MockTest123" || login.Username is not ("mock-client" or "mock-admin"))
                    return LoginResponse.Failure("MOCK_LOGIN", "Thông tin đăng nhập mô phỏng không hợp lệ.");
                _role = login.Username == "mock-admin" ? UserRole.Administrator : UserRole.Client;
                _loggedInAt = now;
                return LoginResponse.Success("mock-only-" + Guid.NewGuid().ToString("N"), now.AddHours(1),
                    new(_role == UserRole.Client ? CustomerId : AdminId, login.Username, _role.Value, 100000m));
            case NetworkMessageTypes.AuthLogout:
                _role = null; _session = null; _loggedInAt = null;
                return new { isSuccess = true, message = "Mock đăng xuất" };
        }
        if (_role is null) throw new InvalidOperationException("Mock: chưa đăng nhập.");
        if (_role == UserRole.Client)
        {
            switch (type)
            {
                case NetworkMessageTypes.SessionStart:
                    _session ??= new(1, 1, _machine, CustomerId, "mock-client", now, null, 10000m, 0m, 100000m, UsageSessionStatuses.InUse, null);
                    return SessionResult<UsageSessionSummary>.Success(_session, "Mock phiên sử dụng");
                case NetworkMessageTypes.SessionGetActive:
                    return _session is null ? SessionResult<UsageSessionSummary>.Failure("MOCK_SESSION", "Không có phiên") : SessionResult<UsageSessionSummary>.Success(_session, "Mock phiên sử dụng");
                case NetworkMessageTypes.SessionEnd:
                    if (_session is null) return SessionResult<UsageSessionSummary>.Failure("MOCK_SESSION", "Không có phiên");
                    var ended = _session with { EndedAt = now, Status = UsageSessionStatuses.Ended, EndReason = "Mock logout" };
                    _session = null;
                    return SessionResult<UsageSessionSummary>.Success(ended, "Mock kết thúc phiên");
                case NetworkMessageTypes.ProductList: return Products();
                case NetworkMessageTypes.ProductPurchase: return InventoryResult<ProductPurchaseReceipt>.Failure("MOCK_READ_ONLY", "Mock chỉ đọc dữ liệu mẫu, không mua hàng.");
            }
        }
        if (_role == UserRole.Administrator)
        {
            switch (type)
            {
                case NetworkMessageTypes.AdminCustomerList: return new[] { new CustomerSummary(CustomerId, "mock-client", "client@example.test", "Khách hàng mẫu", 100000m, true) };
                case NetworkMessageTypes.AdminHourPackageList: return new[] { new HourPackageSummary(1, "Gói mẫu 2 giờ", 2, 20000m, true) };
                case NetworkMessageTypes.AdminInventoryList:
                    if (scenario.TakeFault("inventory")) throw new InvalidOperationException("Mock: lỗi tải tab Kho lần đầu.");
                    return Products();
                case NetworkMessageTypes.AdminInvoiceList: return new[] { new InvoiceSummary(1, 1, 10000m, 5000m, 0m, 15000m, now, InvoiceStatuses.Paid) };
                case NetworkMessageTypes.AdminMachineList: return new[] { new MachineAdminSummary(1, "MOCK-PC", "192.0.2.1", null, ComputerStatuses.Available, now, null, false) };
                case NetworkMessageTypes.AdminAuditList: return new[] { new AdministrativeAuditSummary(1, "mock-admin", "MOCK_LOGIN", "Demo", "1", true, "Dữ liệu minh họa", now) };
                case NetworkMessageTypes.AdminTopUpHistory: return Array.Empty<TopUpHistoryItem>();
                case NetworkMessageTypes.AdminRefundHistory: return Array.Empty<BalanceRefundHistoryItem>();
                case NetworkMessageTypes.AdminMachineHistoryList: return Array.Empty<MachineStatusHistorySummary>();
                case NetworkMessageTypes.AdminRemoteCommandHistory: return Array.Empty<RemoteCommandSummary>();
            }
        }
        throw new InvalidOperationException("Mock: thao tác chưa hỗ trợ hoặc không được phép. Chỉ dùng dữ liệu mẫu.");
    }

    private static ServiceItemSummary[] Products() => new[] { new ServiceItemSummary(1, "Nước mẫu", ServiceItemTypes.Product, "Chai", 5000m, 20, 30, InventoryStates.Normal) };

    public void StartHeartbeat(string machineName)
    {
        lock (_gate)
        {
            if (_disposed || !_verified || _heartbeat is not null) return;
            _heartbeat = HeartbeatLoopAsync(_lifetime.Token);
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(HeartbeatDefaults.Interval, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                SessionBalanceStatus? balance;
                bool lose;
                lock (_gate)
                {
                    lose = _loggedInAt is { } at && DateTimeOffset.UtcNow - at >= TimeSpan.FromSeconds(15) && scenario.TakeFault("lost");
                    balance = _session is null ? null : new(true, false, false, _session.RemainingBalance, TimeSpan.FromHours(10), "Số dư mô phỏng");
                }
                if (lose)
                {
                    SetState(ConnectionState.Disconnected);
                    HeartbeatFailed?.Invoke(this, new IOException("Mock: mất kết nối một lần."));
                    return;
                }
                if (balance is not null) BalanceStatusChanged?.Invoke(this, balance);
                HeartbeatReceived?.Invoke(this, new(1, DateTimeOffset.UtcNow, (int)HeartbeatDefaults.Interval.TotalSeconds, balance, null, ComputerStatuses.Available));
                // Harmless demo event only; never deliver lock/logout or OS commands.
                PushReceived?.Invoke(this, new(new NetworkMessage(Guid.NewGuid().ToString("N"), "MOCK_NOTICE", _machine, null, JsonSerializer.SerializeToElement(new { message = "Mock heartbeat" }))));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public Task DisconnectAsync() => DisposeAsync().AsTask();
    public async ValueTask DisposeAsync()
    {
        Task? heartbeat;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true; _verified = false; _role = null; _session = null; _challenge = null;
            heartbeat = _heartbeat;
        }
        _lifetime.Cancel();
        SetState(ConnectionState.Disconnected);
        if (heartbeat is not null) await heartbeat.ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
