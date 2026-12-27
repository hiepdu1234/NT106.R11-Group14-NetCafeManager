using System.Security.Cryptography;
using System.Text.Json;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Customers;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Monitoring;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Operations;
using NetCafeManager.Shared.Sessions;
using NetCafeManager.Shared.Statistics;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.Client.Networking;

// One scenario per application process; one gateway per connection lifecycle.
// No socket, SMTP, database or production configuration.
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

// Dữ liệu và tác động chỉ nằm trong bộ nhớ của kết nối mô phỏng.
// Lệnh từ xa được mô phỏng ngay tại gateway, không đẩy lệnh OS xuống controller.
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
    private string _computerStatus = ComputerStatuses.Available;
    private string? _maintenanceReason;
    private bool _keyRevoked;
    private MachineHandshakeChallenge? _challenge;
    private UserRole? _role;
    private UsageSessionSummary? _session;
    private Task? _heartbeat;
    private DateTimeOffset? _loggedInAt;
    private long _nextSessionId = 2;
    private long _nextViolationId = 1;
    private int _incidentCount;
    private readonly DateTimeOffset _sampleAt = DateTimeOffset.UtcNow.AddHours(-2);
    private readonly List<UsageSessionSummary> _endedSessions = [];
    private readonly List<RemoteCommandSummary> _commands = [];
    private readonly List<MachineStatusHistorySummary> _statusHistory = [];
    private readonly List<AdministrativeAuditSummary> _audit = [];
    private readonly List<PolicyViolationSummary> _violations = [];
    private readonly List<BlockPolicySummary> _policies =
    [
        new(1, BlockPolicyTypes.Process, "cheatengine.exe", BlockPolicyModes.BlockAndKill, true, "mock-admin", DateTimeOffset.UtcNow),
        new(2, BlockPolicyTypes.Process, "samplegame.exe", BlockPolicyModes.WarnOnly, true, "mock-admin", DateTimeOffset.UtcNow)
    ];
    private List<RunningProcessItem> _processes = [new(100, "explorer.exe", "Màn hình mô phỏng"), new(101, "cheatengine.exe", "Tiến trình mẫu")];
    private DateTimeOffset _reportedAt = DateTimeOffset.UtcNow;
    private Guid? _reportedAccount = CustomerId;
    private string? _reportedUsername = "mock-client";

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

    public async Task<TResponse> SendAsync<TRequest, TResponse>(string messageType, TRequest request,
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
            case NetworkMessageTypes.SetupGetStatus:
                return new SetupStatusResponse(true, true, 10_000m, now);
            case NetworkMessageTypes.SetupInitializeFirstAdmin:
                return AdminResult<InitializeFirstAdminResponse>.Failure("SETUP_ALREADY_COMPLETED", "Mock: hệ thống đã có quản trị viên.");
            case NetworkMessageTypes.MachineEnrollComplete:
                var enroll = Read<CompleteMachineEnrollmentRequest>(data);
                return SessionResult<MachineEnrollmentCompletedDto>.Success(new(1, enroll.ComputerName.Trim(), scenario.KeyBase64, 1), "Mock: ghép máy thành công.");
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
        switch (type)
        {
            case NetworkMessageTypes.MachineRemoteCommandPoll:
                return SessionResult<RemoteCommandPollResponse>.Success(
                new(null, _computerStatus, _maintenanceReason), "Mock: không có lệnh đang chờ.");
            case NetworkMessageTypes.MachineHeartbeat:
                return HeartbeatAck(now);
            case NetworkMessageTypes.MachineProcessReport:
                return ReportProcesses(Read<ProcessReportRequest>(data), now);
            case NetworkMessageTypes.AuthLogin:
                var login = Read<LoginRequest>(data);
                if (_role is not null || login.Password != "MockTest123" || login.Username is not ("mock-client" or "mock-admin"))
                    return LoginResponse.Failure("MOCK_LOGIN", "Thông tin đăng nhập mô phỏng không hợp lệ.");
                _role = login.Username == "mock-admin" ? UserRole.Administrator : UserRole.Client;
                _loggedInAt = now;
                return LoginResponse.Success("mock-only-" + Guid.NewGuid().ToString("N"), now.AddHours(1),
                    new(_role == UserRole.Client ? CustomerId : AdminId, login.Username, _role.Value, 100000m));
            case NetworkMessageTypes.AuthLogout:
                EndCurrentSession(now, "Mock đăng xuất");
                _role = null; _loggedInAt = null;
                return new { isSuccess = true, message = "Mock đăng xuất" };
        }
        if (_role is null) throw new InvalidOperationException("Mock: chưa đăng nhập.");
        if (_role == UserRole.Client)
        {
            switch (type)
            {
                case NetworkMessageTypes.SessionStart:
                    if (_computerStatus is ComputerStatuses.Maintenance or ComputerStatuses.Incident or ComputerStatuses.Locked or ComputerStatuses.Disconnected)
                        return SessionResult<UsageSessionSummary>.Failure("MOCK_MACHINE_UNAVAILABLE", "Mock: máy trạm chưa sẵn sàng.");
                    _session ??= new(_nextSessionId++, 1, _machine, CustomerId, "mock-client", now, null, 10000m, 0m, 100000m, UsageSessionStatuses.InUse, null);
                    _computerStatus = ComputerStatuses.InUse;
                    return SessionResult<UsageSessionSummary>.Success(_session, "Mock phiên sử dụng");
                case NetworkMessageTypes.SessionGetActive:
                    return _session is null ? SessionResult<UsageSessionSummary>.Failure("MOCK_SESSION", "Không có phiên") : SessionResult<UsageSessionSummary>.Success(_session, "Mock phiên sử dụng");
                case NetworkMessageTypes.SessionEnd:
                    if (_session is null) return SessionResult<UsageSessionSummary>.Failure("MOCK_SESSION", "Không có phiên");
                    var ended = EndCurrentSession(now, Read<EndUsageSessionRequest>(data).Reason ?? "Mock kết thúc phiên")!;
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
                case NetworkMessageTypes.AdminInvoiceList: return new[] { SampleInvoice(now) };
                case NetworkMessageTypes.AdminInvoiceSessionList:
                    return new[] { new UninvoicedSessionSummary(2, "mock-client", "Khách hàng mẫu", _machine, now.AddHours(-1), now, 10000m, 5000m) };
                case NetworkMessageTypes.AdminInvoiceSetStatus:
                    var invoice = Read<InvoiceStatusRequest>(data);
                    return invoice.InvoiceId == 1 && invoice.Status == InvoiceStatuses.Paid
                        ? InvoiceResult<InvoiceSummary>.Success(SampleInvoice(now), "Mock: hóa đơn đã thanh toán.")
                        : InvoiceResult<InvoiceSummary>.Failure("MOCK_INVOICE_STATUS", "Chỉ có thể chuyển hóa đơn hợp lệ sang đã thanh toán.");
                case NetworkMessageTypes.AdminMachineList: return new[] { MachineSummary(now) };
                case NetworkMessageTypes.AdminMachineSetStatus: return SetMachineStatus(Read<SetMachineStatusRequest>(data), now);
                case NetworkMessageTypes.AdminMachineHistoryList:
                    return _statusHistory.Where(x => x.ComputerId == Read<MachineStatusHistoryRequest>(data).ComputerId).OrderByDescending(x => x.ChangedAt).ToArray();
                case NetworkMessageTypes.AdminCloudSyncStatus:
                    return new CloudSyncStatusSummary(false, false, 0, 0, null, "Chế độ Mock cục bộ (không kết nối Supabase).");
                case NetworkMessageTypes.AdminMachineCreateEnrollment:
                    var createEnroll = Read<CreateMachineEnrollmentRequest>(data);
                    return AdminResult<MachineEnrollmentIssuedDto>.Success(new(Guid.NewGuid(), 1, createEnroll.ComputerName, "MOCK-2345-6789-ABCD", now.AddMinutes(15), createEnroll.DeviceType), "Mock: đã tạo mã ghép máy mẫu.");
                case NetworkMessageTypes.AdminMachineRevokeKey:
                    var revoke = Read<RevokeMachineKeyRequest>(data);
                    if (revoke.ComputerId != 1) return AdminResult<MachineKeyRevokedDto>.Failure("MOCK_MACHINE", "Không tìm thấy máy trạm.");
                    _keyRevoked = true;
                    return AdminResult<MachineKeyRevokedDto>.Success(new(1, _machine, 2, now), "Mock: đã thu hồi khóa máy mẫu.");
                case NetworkMessageTypes.AdminRemoteCommandQueue: return SimulateRemoteCommand(Read<QueueRemoteCommandRequest>(data), now);
                case NetworkMessageTypes.AdminRemoteCommandHistory:
                    return _commands.Where(x => x.ComputerId == Read<RemoteCommandHistoryRequest>(data).ComputerId).OrderByDescending(x => x.SentAt).ToArray();
                case NetworkMessageTypes.AdminWakeOnLan: return SimulateWakeOnLan(Read<WakeOnLanRequest>(data), now);
                case NetworkMessageTypes.AdminHostLanInfo: return new HostLanInfoSummary("MOCK-HOST", "0.0.0.0", 5050, new[] { "192.0.2.10" }, false, null, 10000m, now);
                case NetworkMessageTypes.AdminProcessSnapshotList: return ProcessSnapshots(Read<AdminProcessSnapshotRequest>(data).ComputerId);
                case NetworkMessageTypes.AdminBlockPolicyList: return _policies.OrderBy(x => x.Id).ToArray();
                case NetworkMessageTypes.AdminBlockPolicySave: return SavePolicy(Read<SaveBlockPolicyRequest>(data), now);
                case NetworkMessageTypes.AdminBlockPolicyToggle: return TogglePolicy(Read<ToggleBlockPolicyRequest>(data), now);
                case NetworkMessageTypes.AdminViolationList:
                    var filter = Read<PolicyViolationFilterRequest>(data);
                    return _violations.Where(x => filter.ComputerId == 0 || x.ComputerId == filter.ComputerId)
                        .OrderByDescending(x => x.DetectedAt).Take(Math.Clamp(filter.Limit, 1, 1000)).ToArray();
                case NetworkMessageTypes.AdminStatisticsOverview:
                    return Statistics(Read<StatisticsQueryRequest>(data), now);
                case NetworkMessageTypes.AdminAuditList:
                    return _audit.Prepend(new AdministrativeAuditSummary(0, "mock-admin", "MOCK_LOGIN", "Demo", "1", true, "Dữ liệu minh họa", now)).ToArray();
                case NetworkMessageTypes.AdminHealthGet:
                    return new HealthReport(now, HealthLevels.Good, [new("DATABASE", "SQL Server", HealthLevels.Good, "Mock: dữ liệu mẫu, không có SQL Server.")], [],
                        new ServerActivity("Mock", now, 1, 1, 0, 0, 0, 5), new BackupStatus(false, null, 24, 14, false, null, null, []));
                case NetworkMessageTypes.AdminBackupNow:
                    return AdminResult<BackupStatus>.Failure("MOCK_READ_ONLY", "Mock: không có CSDL thật để sao lưu.");
                case NetworkMessageTypes.AdminUpdateOverview: return new UpdateOverview(null, [], [new(1, _machine, MachineDeviceTypes.Client, "Mock", true, CanUpdate: false)]);
                case NetworkMessageTypes.AdminUpdateStart:
                    return AdminResult<IReadOnlyList<string>>.Failure("MOCK_READ_ONLY", "Mock: không có máy thật để cập nhật.");
                case NetworkMessageTypes.AdminUpdateCancel:
                    return AdminResult<int>.Failure("MOCK_READ_ONLY", "Mock: không có máy thật để cập nhật.");
                case NetworkMessageTypes.AdminTopUpHistory: return Array.Empty<TopUpHistoryItem>();
                case NetworkMessageTypes.AdminRefundHistory: return Array.Empty<BalanceRefundHistoryItem>();
            }
        }
        throw new InvalidOperationException("Mock: thao tác chưa hỗ trợ hoặc không được phép. Chỉ dùng dữ liệu mẫu.");
    }

    private MachineAdminSummary MachineSummary(DateTimeOffset now) => new(1, _machine, "192.0.2.1", null, _computerStatus,
        now, _maintenanceReason, _session is not null,
        _computerStatus == ComputerStatuses.Disconnected ? MachineConnectionStatuses.Disconnected : MachineConnectionStatuses.Normal,
        1, now, null, true, _keyRevoked, _session?.Username, _session?.StartedAt, _session?.RemainingBalance,
        _session is null ? null : TimeSpan.FromHours(10), BalanceWarningLevels.None);

    private AdminResult<MachineAdminSummary> SetMachineStatus(SetMachineStatusRequest request, DateTimeOffset now)
    {
        if (request.ComputerId != 1) return AdminResult<MachineAdminSummary>.Failure("MOCK_MACHINE", "Không tìm thấy máy trạm.");
        if (request.Status is not (ComputerStatuses.Available or ComputerStatuses.Locked or ComputerStatuses.Maintenance or ComputerStatuses.Incident))
            return AdminResult<MachineAdminSummary>.Failure("MOCK_STATUS", "Trạng thái máy trạm không hợp lệ.");
        string previous = _computerStatus;
        if (request.Status is ComputerStatuses.Maintenance or ComputerStatuses.Incident) EndCurrentSession(now, "Mock bảo trì / sự cố");
        _computerStatus = request.Status;
        _maintenanceReason = request.Status is ComputerStatuses.Maintenance or ComputerStatuses.Incident ? request.Reason : null;
        if (request.Status == ComputerStatuses.Incident) _incidentCount++;
        _statusHistory.Add(new(_statusHistory.Count + 1, 1, _machine, previous, _computerStatus, request.Reason, "mock-admin", now));
        return AdminResult<MachineAdminSummary>.Success(MachineSummary(now), "Mock: đã đổi trạng thái máy.");
    }

    private AdminResult<RemoteCommandSummary> SimulateRemoteCommand(QueueRemoteCommandRequest request, DateTimeOffset now)
    {
        if (request.ComputerId != 1) return AdminResult<RemoteCommandSummary>.Failure("MOCK_MACHINE", "Không tìm thấy máy trạm.");
        if (request.CommandType is not (RemoteCommandTypes.LockComputer or RemoteCommandTypes.UnlockComputer or RemoteCommandTypes.LogoutComputer or RemoteCommandTypes.ShutdownComputer or RemoteCommandTypes.RestartComputer))
            return AdminResult<RemoteCommandSummary>.Failure("MOCK_COMMAND", "Lệnh điều khiển không hợp lệ.");
        if (request.CommandType is RemoteCommandTypes.LogoutComputer or RemoteCommandTypes.ShutdownComputer or RemoteCommandTypes.RestartComputer)
            EndCurrentSession(now, "Mock lệnh từ xa");
        _computerStatus = request.CommandType switch
        {
            RemoteCommandTypes.LockComputer => ComputerStatuses.Locked,
            RemoteCommandTypes.ShutdownComputer => ComputerStatuses.Disconnected,
            _ => ComputerStatuses.Available
        };
        _maintenanceReason = null;
        if (request.CommandType == RemoteCommandTypes.ShutdownComputer) _incidentCount++;
        var command = new RemoteCommandSummary(Guid.NewGuid(), 1, _machine, "mock-admin", request.CommandType,
            RemoteCommandStatuses.Succeeded, now, now, now, null);
        _commands.Add(command);
        _audit.Add(new(_audit.Count + 1, "mock-admin", NetworkMessageTypes.AdminRemoteCommandQueue, "Computer", "1", true,
            "Chỉ mô phỏng lệnh " + request.CommandType + "; không điều khiển Windows.", now));
        return AdminResult<RemoteCommandSummary>.Success(command, "Mock: đã mô phỏng lệnh; không thực thi lệnh trên Windows.");
    }

    private AdminResult<WakeOnLanResponse> SimulateWakeOnLan(WakeOnLanRequest request, DateTimeOffset now)
    {
        if (request.ComputerId != 1) return AdminResult<WakeOnLanResponse>.Failure("MOCK_MACHINE", "Không tìm thấy máy trạm.");
        string raw = (request.MacAddressOverride ?? "").Trim().Replace(":", "").Replace("-", "").Replace(".", "");
        if (raw.Length != 12 || !raw.All(Uri.IsHexDigit))
            return AdminResult<WakeOnLanResponse>.Failure("MOCK_MAC", "Hãy cung cấp địa chỉ MAC hợp lệ gồm 6 byte.");
        if (request.Port is < 1 or > 65535)
            return AdminResult<WakeOnLanResponse>.Failure("MOCK_PORT", "Cổng Wake-on-LAN phải từ 1 đến 65535.");
        string broadcast = string.IsNullOrWhiteSpace(request.BroadcastAddress) ? "255.255.255.255" : request.BroadcastAddress;
        if (!System.Net.IPAddress.TryParse(broadcast, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return AdminResult<WakeOnLanResponse>.Failure("MOCK_BROADCAST", "Địa chỉ broadcast phải là IPv4 hợp lệ.");
        string mac = string.Join(":", Enumerable.Range(0, 6).Select(i => raw.Substring(i * 2, 2).ToUpperInvariant()));
        return AdminResult<WakeOnLanResponse>.Success(new(1, _machine, mac, $"{ip}:{request.Port}", 102, now),
            "Mock: đã mô phỏng gửi magic packet; không gửi UDP thật.");
    }

    private AdminResult<BlockPolicySummary> SavePolicy(SaveBlockPolicyRequest request, DateTimeOffset now)
    {
        string name = ProtectedProcessNames.ToCanonicalProcessFileName(request.ProcessName);
        if (ProtectedProcessNames.IsProtected(name))
            return AdminResult<BlockPolicySummary>.Failure("MOCK_PROTECTED_PROCESS", "Tên chương trình trống hoặc thuộc tiến trình được bảo vệ.");
        if (request.Mode is not (BlockPolicyModes.BlockAndKill or BlockPolicyModes.WarnOnly))
            return AdminResult<BlockPolicySummary>.Failure("MOCK_POLICY_MODE", "Chế độ chính sách không hợp lệ.");
        var existing = request.PolicyId is { } id ? _policies.FirstOrDefault(x => x.Id == id) :
            _policies.FirstOrDefault(x => x.Type == BlockPolicyTypes.Process && x.Value.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (request.PolicyId is not null && (existing is null || existing.Type != BlockPolicyTypes.Process))
            return AdminResult<BlockPolicySummary>.Failure("MOCK_POLICY_NOT_FOUND", "Không tìm thấy chính sách tiến trình.");
        if (_policies.Any(x => x.Type == BlockPolicyTypes.Process && x.Id != existing?.Id && x.Value.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return AdminResult<BlockPolicySummary>.Failure("MOCK_POLICY_DUPLICATE", "Chương trình đã có chính sách.");
        var policy = existing is null
            ? new BlockPolicySummary(_policies.Select(x => x.Id).DefaultIfEmpty().Max() + 1, BlockPolicyTypes.Process, name, request.Mode, request.IsActive, "mock-admin", now)
            : existing with { Value = name, Mode = request.Mode, IsActive = request.IsActive };
        if (existing is not null) _policies.Remove(existing);
        _policies.Add(policy);
        return AdminResult<BlockPolicySummary>.Success(policy, "Mock: đã lưu chính sách.");
    }

    private AdminResult<BlockPolicySummary> TogglePolicy(ToggleBlockPolicyRequest request, DateTimeOffset now)
    {
        string name = ProtectedProcessNames.ToCanonicalProcessFileName(request.ProcessName);
        var existing = request.PolicyId is { } id ? _policies.FirstOrDefault(x => x.Id == id) :
            _policies.FirstOrDefault(x => x.Type == BlockPolicyTypes.Process && x.Value.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (request.PolicyId is not null && existing is null)
            return AdminResult<BlockPolicySummary>.Failure("MOCK_POLICY_NOT_FOUND", "Không tìm thấy chính sách.");
        return SavePolicy(new(existing?.Id, existing?.Value ?? request.ProcessName,
            request.Mode ?? existing?.Mode ?? BlockPolicyModes.BlockAndKill, request.IsActive), now);
    }

    private BlockPolicySummary? ActivePolicy(string processName) => _policies.FirstOrDefault(x => x.Type == BlockPolicyTypes.Process &&
        x.IsActive && ProtectedProcessNames.NormalizeExecutableName(x.Value) == ProtectedProcessNames.NormalizeExecutableName(processName));

    private ClientRunningProcessView[] ProcessSnapshots(int computerId)
    {
        if (computerId is not (0 or 1) || _computerStatus == ComputerStatuses.Disconnected) return [];
        return _processes.Select(process =>
        {
            var policy = ActivePolicy(process.ProcessName);
            return new ClientRunningProcessView(1, _machine, _reportedAccount, _reportedUsername, process.ProcessId, process.ProcessName,
                process.WindowTitle, policy is not null, policy?.Mode, policy?.Id, _reportedAt);
        }).ToArray();
    }

    private SessionResult<ProcessReportResponse> ReportProcesses(ProcessReportRequest request, DateTimeOffset now)
    {
        if (request.Processes is null) return SessionResult<ProcessReportResponse>.Failure("MOCK_PROCESS_REPORT", "Danh sách tiến trình không hợp lệ.");
        foreach (var action in request.LastActions ?? Array.Empty<ReportedProcessAction>())
        {
            if (action is null) continue;
            int index = _violations.FindLastIndex(x => x.BlockPolicyId == action.BlockPolicyId && x.PolicyMode == BlockPolicyModes.BlockAndKill &&
                ProtectedProcessNames.NormalizeExecutableName(x.DetectedValue) == ProtectedProcessNames.NormalizeExecutableName(action.ProcessName) &&
                now - x.DetectedAt <= ProcessMonitoringDefaults.ViolationDeduplicationWindow);
            if (index >= 0) _violations[index] = _violations[index] with
            {
                ActionTaken = action.Terminated ? ViolationActions.BlockedAndTerminated : ViolationActions.TerminateFailed
            };
        }
        _reportedAt = now;
        _reportedAccount = _role == UserRole.Client ? CustomerId : null;
        _reportedUsername = _role == UserRole.Client ? "mock-client" : null;
        _processes = request.Processes.Where(x => x is not null && x.ProcessId > 0 && ProtectedProcessNames.NormalizeExecutableName(x.ProcessName).Length > 0)
            .GroupBy(x => x.ProcessId).Select(x => x.First()).Take(ProcessMonitoringDefaults.MaxProcessesPerReport)
            .Select(x => x with { ProcessName = ProtectedProcessNames.ToCanonicalProcessFileName(x.ProcessName) }).ToList();
        var detected = new List<DetectedProcessViolation>();
        foreach (var group in _processes.GroupBy(x => ProtectedProcessNames.NormalizeExecutableName(x.ProcessName)))
        {
            var process = group.First();
            var policy = ActivePolicy(process.ProcessName);
            if (policy is null) continue;
            var violation = _violations.LastOrDefault(x => x.BlockPolicyId == policy.Id && x.AccountId == _reportedAccount &&
                ProtectedProcessNames.NormalizeExecutableName(x.DetectedValue) == group.Key && now - x.DetectedAt <= ProcessMonitoringDefaults.ViolationDeduplicationWindow);
            if (violation is null)
            {
                violation = new(_nextViolationId++, 1, _machine, _reportedAccount, _reportedUsername, policy.Id, policy.Mode,
                    process.ProcessName, ViolationActions.Warned, now);
                _violations.Add(violation);
            }
            bool terminate = policy.Mode == BlockPolicyModes.BlockAndKill && !ProtectedProcessNames.IsProtected(process.ProcessName);
            detected.Add(new(violation.Id, policy.Id, process.ProcessName, policy.Mode, terminate,
                terminate ? "Chương trình bị chặn theo chính sách quản trị." : "Chương trình thuộc chính sách cảnh báo."));
        }
        return SessionResult<ProcessReportResponse>.Success(new(now, _processes.Count, detected), "Mock: đã nhận báo cáo tiến trình.");
    }

    private UsageStatisticsOverview Statistics(StatisticsQueryRequest query, DateTimeOffset now)
    {
        bool InRange(DateTimeOffset at) => (query.FromUtc is null || at >= query.FromUtc.Value) && (query.ToUtc is null || at <= query.ToUtc.Value);
        var sample = new UsageSessionSummary(1, 1, _machine, CustomerId, "mock-client", _sampleAt, _sampleAt.AddHours(1), 10000m, 10000m, 100000m, UsageSessionStatuses.Ended, "Phiên mẫu");
        var sessions = _endedSessions.Prepend(sample).Concat(_session is { } current ? new[] { current } : Array.Empty<UsageSessionSummary>())
            .Where(x => InRange(x.StartedAt)).ToArray();
        double minutes = sessions.Sum(x => Math.Max(0, ((x.EndedAt ?? now) - x.StartedAt).TotalMinutes));
        decimal usage = sessions.Sum(x => x.EndedAt is null ? decimal.Round((decimal)Math.Max(0, (now - x.StartedAt).TotalHours) * x.HourlyRate, 2) : x.UsageCost);
        decimal service = InRange(_sampleAt) ? 5000m : 0m;
        decimal topUp = InRange(_sampleAt) ? 100000m : 0m;
        var violations = _violations.Where(x => InRange(x.DetectedAt)).ToArray();
        return new(now, sessions.Length, minutes / 60d, usage, service, topUp, violations.Length,
            new[] { new AccountUsageStatisticSummary(CustomerId, "mock-client", "Khách hàng mẫu", 100000m, true, sessions.Length, minutes,
                usage, service, topUp, violations.Count(x => x.AccountId == CustomerId), sessions.Length == 0 ? null : sessions.Max(x => x.StartedAt)) },
            new[] { new MachineUsageStatisticSummary(1, _machine, _computerStatus,
                _computerStatus == ComputerStatuses.Disconnected ? MachineConnectionStatuses.Disconnected : MachineConnectionStatuses.Normal,
                sessions.Length, minutes, usage, _commands.Count(x => InRange(x.SentAt)), _incidentCount, violations.Length, now) });
    }

    private UsageSessionSummary? EndCurrentSession(DateTimeOffset now, string reason)
    {
        if (_session is not { } active) return null;
        var ended = active with
        {
            EndedAt = now,
            Status = UsageSessionStatuses.Ended,
            EndReason = reason,
            UsageCost = decimal.Round((decimal)Math.Max(0, (now - active.StartedAt).TotalHours) * active.HourlyRate, 2)
        };
        _endedSessions.Add(ended);
        _session = null;
        if (_computerStatus == ComputerStatuses.InUse) _computerStatus = ComputerStatuses.Available;
        return ended;
    }

    private static InvoiceSummary SampleInvoice(DateTimeOffset now) => new(1, 1, 10000m, 5000m, 0m, 15000m, now, InvoiceStatuses.Paid);
    private static ServiceItemSummary[] Products() => new[] { new ServiceItemSummary(1, "Nước mẫu", ServiceItemTypes.Product, "Chai", 5000m, 20, 30, InventoryStates.Normal) };
    private SessionBalanceStatus? Balance() => _session is null ? null : new(true, false, false, _session.RemainingBalance, TimeSpan.FromHours(10), "Số dư mô phỏng", BalanceWarningLevels.None);
    private MachineHeartbeatAck HeartbeatAck(DateTimeOffset now) => new(1, now, (int)HeartbeatDefaults.Interval.TotalSeconds, Balance(), null, _computerStatus, _maintenanceReason);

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
                MachineHeartbeatAck ack;
                bool lose;
                lock (_gate)
                {
                    lose = _loggedInAt is { } at && DateTimeOffset.UtcNow - at >= TimeSpan.FromSeconds(15) && scenario.TakeFault("lost");
                    ack = HeartbeatAck(DateTimeOffset.UtcNow);
                }
                if (lose)
                {
                    SetState(ConnectionState.Disconnected);
                    HeartbeatFailed?.Invoke(this, new IOException("Mock: mất kết nối một lần."));
                    return;
                }
                if (ack.BalanceStatus is { } balance) BalanceStatusChanged?.Invoke(this, balance);
                HeartbeatReceived?.Invoke(this, ack);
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
