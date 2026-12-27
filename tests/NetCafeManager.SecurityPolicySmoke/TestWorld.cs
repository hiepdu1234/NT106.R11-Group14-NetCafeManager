using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Database;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Administration;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Authentication.Registration;
using NetCafeManager.Server.Authentication.TwoFactor;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Billing;
using NetCafeManager.Server.Customers;
using NetCafeManager.Server.Inventory;
using NetCafeManager.Server.Invoices;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Monitoring;
using NetCafeManager.Server.Networking;
using NetCafeManager.Server.Operations;
using NetCafeManager.Server.Sessions;
using NetCafeManager.Server.Updates;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Security;
using NetCafeManager.Shared.Sessions;

/// <summary>The database of the test with its accounts, machines and their raw keys.</summary>
internal sealed class World(string connection)
{
    private readonly Pbkdf2PasswordHasher _hasher = new(Pbkdf2PasswordHasher.MinimumAcceptedIterations);
    private readonly Dictionary<string, string> _keys = new(StringComparer.OrdinalIgnoreCase);

    internal string Connection => connection;
    internal byte[] Master { get; } = RandomNumberGenerator.GetBytes(32);
    internal List<string> Otps { get; } = [];

    /// <summary>Secrets and recovery codes of two-factor login, as they were shown to people.</summary>
    internal List<string> TwoFactorSecrets { get; } = [];
    internal IEnumerable<string> Secrets => _keys.Values.Concat(Otps).Concat(TwoFactorSecrets).Append(Convert.ToBase64String(Master));
    internal string KeyOf(string machine) => _keys[machine];

    internal static IEnumerable<string> AllMessageTypes() =>
        new[] { typeof(NetworkMessageTypes), typeof(RegistrationMessageTypes) }
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!);

    /// <summary>A database as migrations 001 to 008 of the LAN package left it, already in use.</summary>
    internal async Task CreateOldDatabaseAsync(string adminPassword, string customerPassword)
    {
        string source = Path.Combine(AppContext.BaseDirectory, "DatabaseMigrations");
        string old = Path.Combine(Path.GetTempPath(), "NetCafeManager-Old-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(old);
        try
        {
            // 008a came after 011, so that database did not have it.
            foreach (string file in Directory.GetFiles(source, "*.sql").Where(file => string.CompareOrdinal(Path.GetFileName(file), "008a") < 0))
                File.Copy(file, Path.Combine(old, Path.GetFileName(file)));
            // The LAN package had its own migration 007, with the machine keys.
            foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures"), "*.sql"))
                File.Copy(file, Path.Combine(old, Path.GetFileName(file)), overwrite: true);
            DatabaseInitializationResult result = await new SqlServerDatabaseInitializer().InitializeAsync(
                new DatabaseSetupOptions(connection, old), CancellationToken.None);
            if (!result.IsSuccess || result.AppliedMigrations.Count != 8)
                throw new InvalidOperationException("Old database: " + result.Message);
        }
        finally
        {
            Directory.Delete(old, recursive: true);
        }

        await InsertAccountAsync(Guid.NewGuid(), "quantri", adminPassword, "Administrator", 0m);
        Guid customer = Guid.NewGuid();
        await InsertAccountAsync(customer, "khach-cu", customerPassword, "Client", 100_000m);
        int client = await InsertMachineAsync("MAY-CU");
        await InsertMachineAsync("QUAY-CU");
        await ExecuteAsync(
            "INSERT dbo.PHIEN_SU_DUNG (MaMay, MaTK, ThoiGianBatDau, ThoiGianKetThuc, DonGiaGioApDung, TrangThai, LyDoKetThuc) " +
            "VALUES (@m, @a, '2026-11-01', '2026-11-01 01:00', 10000, N'KetThuc', N'KhachKetThuc')",
            ("@m", client), ("@a", customer));
    }

    internal async Task<Guid> AddCustomerAsync(string username, string password, decimal balance)
    {
        Guid id = Guid.NewGuid();
        await InsertAccountAsync(id, username, password, "Client", balance);
        return id;
    }

    internal async Task<Guid> AddAdministratorAsync(string username, string password)
    {
        Guid id = Guid.NewGuid();
        await InsertAccountAsync(id, username, password, "Administrator", 0m);
        return id;
    }

    /// <summary>All text the database keeps about two-factor login.</summary>
    internal async Task<string> StoredTwoFactorTextAsync()
    {
        await using NetCafeDbContext db = Open();
        return string.Join('\n', await db.AccountTwoFactors.Select(row => row.ProtectedSecretBase64)
            .Concat(db.AccountRecoveryCodes.Select(row => row.CodeHashBase64)).ToListAsync());
    }

    internal async Task AddMachineAsync(string name, string? deviceType)
    {
        await InsertMachineAsync(name);
        await ExecuteAsync("UPDATE dbo.MAY_TINH SET LoaiMay = @t WHERE TenMay = @n",
            ("@t", (object?)deviceType ?? DBNull.Value), ("@n", name));
    }

    internal async Task<(AuthenticatedUser Actor, VerifiedMachine Machine)> CommandPartiesAsync(
        string administrator, string machine, DateTimeOffset now)
    {
        await using NetCafeDbContext db = Open();
        Account account = await db.Accounts.AsNoTracking().SingleAsync(row => row.Username == administrator);
        Computer computer = await db.Computers.AsNoTracking().SingleAsync(row => row.Name == machine);
        return (new AuthenticatedUser(account.Id, account.Username, UserRole.Administrator, 0),
            new VerifiedMachine(computer.Id, computer.Name, now, now.AddDays(3)));
    }

    /// <summary>Fills the log with the longest text it can hold.</summary>
    internal Task FillAuditLogAsync(string administrator, int rows) => ExecuteAsync(
        "INSERT dbo.NHAT_KY_QUAN_TRI (MaAdmin, HanhDong, LoaiDoiTuong, MaDoiTuong, ThanhCong, MoTa, ThoiDiem, MayNguon) " +
        "SELECT TOP (@n) (SELECT MaTK FROM dbo.TAI_KHOAN WHERE TenDangNhap = @u), 'TEST', 'Test', N'đ', 1, REPLICATE(N'ờ', 500), SYSUTCDATETIME(), N'MÁY' " +
        "FROM sys.all_objects",
        ("@n", rows), ("@u", administrator));

    internal async Task<string> MachineStatusAsync(string name)
    {
        await using NetCafeDbContext db = Open();
        return (await db.Computers.AsNoTracking().SingleAsync(row => row.Name == name)).Status;
    }

    internal async Task<string?> DeviceTypeAsync(string name)
    {
        await using NetCafeDbContext db = Open();
        return (await db.Computers.AsNoTracking().SingleAsync(row => row.Name == name)).DeviceType;
    }

    internal async Task<UsageSession> SessionAsync(long id)
    {
        await using NetCafeDbContext db = Open();
        return await db.UsageSessions.AsNoTracking().SingleAsync(row => row.Id == id);
    }

    private NetCafeDbContext Open() =>
        new(new DbContextOptionsBuilder<NetCafeDbContext>().UseSqlServer(connection).Options);

    // Written as SQL because the entities already have the columns of migration 009.
    private Task InsertAccountAsync(Guid id, string username, string password, string role, decimal balance)
    {
        PasswordHash hash = _hasher.HashPassword(password);
        return ExecuteAsync(
            "INSERT dbo.TAI_KHOAN (MaTK, TenDangNhap, PasswordAlgorithm, IterationCount, PasswordSaltBase64, PasswordHashBase64, Email, VaiTro, SoDu, EmailVerified) " +
            "VALUES (@id, @u, @al, @it, @salt, @hash, @mail, @role, @money, 1)",
            ("@id", id), ("@u", username), ("@al", hash.Algorithm), ("@it", hash.Iterations),
            ("@salt", hash.SaltBase64), ("@hash", hash.HashBase64), ("@mail", username + "@test.vn"),
            ("@role", role), ("@money", balance));
    }

    private async Task<int> InsertMachineAsync(string name)
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        using var protector = new MachineKeyProtector(Master);
        _keys[name] = Convert.ToBase64String(key);
        return Convert.ToInt32(await ExecuteAsync(
            "INSERT dbo.MAY_TINH (TenMay, ProtectedKeyBase64) VALUES (@n, @k); SELECT SCOPE_IDENTITY();",
            ("@n", name), ("@k", protector.ProtectKey(name, key))));
    }

    internal async Task<object?> ExecuteAsync(string sql, params (string Name, object Value)[] values)
    {
        await using var open = new SqlConnection(connection);
        await open.OpenAsync();
        await using SqlCommand command = open.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync();
    }
}

/// <summary>The real server, put together the way Program.cs does it.</summary>
internal sealed class TestServer : IAsyncDisposable, IPasswordResetCodeSender
{
    private readonly World _world;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _stop = new();
    private readonly MachineKeyProtector _protector;
    private readonly X509Certificate2? _certificate;
    private readonly Dictionary<string, string> _otps = [];
    private readonly TcpServer _server;
    private readonly Task _running;

    internal AuthenticationServices Services { get; }
    internal HealthMonitor Health { get; }

    private TestServer(
        World world, ConnectionLimits? limits, TimeProvider? clock, SslProtocols? tls, BackupOptions? backups, string? healthDatabase, string? updateDirectory)
    {
        _world = world;
        _clock = clock ?? TimeProvider.System;
        string db = world.Connection;
        _protector = new MachineKeyProtector(world.Master);
        _certificate = tls is null ? null : CreateCertificate();
        Services = AuthenticationSetup.CreateServicesForSqlServer(
            db, this, world.Master, _clock, Pbkdf2PasswordHasher.MinimumAcceptedIterations,
            new SqlServerRegistrationRepository(db), new CapturingSender());

        var audit = new AdministrativeAuditService(db, _clock);
        var usage = new UsageSessionService(db, 10_000m, _clock);
        var commands = new RemoteCommandService(db, _clock);
        var enrollment = new MachineEnrollmentService(db, _protector, _clock);
        var connections = new MachineConnectionRegistry(_clock);
        var access = new AccessRevoker(Services.Sessions, usage, connections);
        Services.PasswordReset.PasswordChanged = id => access.RevokeAsync(id, AccessRevocation.PasswordChanged);
        var sessions = new SessionTcpHandler(usage, Services.Authentication);
        var metrics = new ServerMetrics(_clock);
        var backupJob = new DatabaseBackupJob(db, backups ?? new BackupOptions(), _clock);
        Health = new HealthMonitor(
            new HealthChecks(healthDatabase ?? db, backupJob, metrics, connections, _certificate?.NotAfter, new HealthLimits(), _clock, ServerLog.File),
            backupJob, metrics, connections, timeProvider: _clock);
        backupJob.Finished = Health.RefreshAsync;
        _server = new TcpServer(
            IPAddress.Loopback,
            0,
            new AuthTcpHandler(Services.Authentication, audit),
            new MachineTcpHandler(
                new MachineHandshakeService(db, new SqlServerMachineKeyProvider(db, _protector), _clock),
                new MachineHeartbeatService(db, _clock), sessions, commands, _clock),
            sessions,
            new PasswordResetTcpHandler(Services.PasswordReset),
            new ProductPurchaseTcpHandler(new ProductPurchaseService(db), new ProductInventoryService(db), Services.Authentication),
            new AdminOperationsTcpHandler(
                new CustomerManagementService(db, new Pbkdf2PasswordHasher(Pbkdf2PasswordHasher.MinimumAcceptedIterations)),
                new HourPackageService(db), new TopUpService(db), new ProductInventoryService(db), new InvoiceService(db),
                new BalanceRefundService(db), Services.Authentication, new MachineAdministrationService(db, _clock),
                commands, audit, enrollment, processMonitoring: new ProcessMonitoringService(db, _clock),
                access: access, programVersionOf: connections.ProgramVersionOf),
            _certificate,
            _clock,
            // A test that moves the clock by hours must not look like a lost machine.
            heartbeatTimeout: clock is null ? null : TimeSpan.FromDays(2),
            heartbeatCheckInterval: TimeSpan.FromMilliseconds(500),
            registrationHandler: new RegistrationTcpHandler(Services.Registration!, _clock),
            setupHandler: new SetupAndEnrollmentTcpHandler(
                new SystemSetupService(db, _protector, "KHONG-DUNG-TRONG-THU", new Pbkdf2PasswordHasher(), _clock), enrollment, 10_000m),
            authorizationGate: new AuthorizationGate(Services.Authentication, new MachineDeviceTypeService(db), _clock),
            limits: limits,
            connections: connections,
            tlsProtocols: tls ?? SslProtocols.None,
            twoFactorHandler: new TwoFactorTcpHandler(Services.TwoFactor, audit, _clock),
            operationsHandler: new OperationsTcpHandler(Health, backupJob, audit),
            metrics: metrics,
            updateHandler: new UpdateTcpHandler(new ClientUpdateService(db, new ClientReleaseStore(updateDirectory), connections, _clock), audit));
        _running = _server.StartAsync(_stop.Token);
        _ = backupJob.RunAsync(_stop.Token);
    }

    internal static async Task<TestServer> StartAsync(
        World world, ConnectionLimits? limits = null, TimeProvider? clock = null, SslProtocols? tls = null,
        BackupOptions? backups = null, string? healthDatabase = null, string? updateDirectory = null)
    {
        var server = new TestServer(world, limits, clock, tls, backups, healthDatabase, updateDirectory);
        while (server._server.BoundEndpoint is null) await Task.Delay(10);
        return server;
    }

    internal static NetworkMessage Message(string type, object payload) =>
        new(Guid.NewGuid().ToString("N"), type, null, null, JsonSerializer.SerializeToElement(payload, RawClient.Web));

    /// <param name="tls">Null for plain TCP, None to connect and then never start TLS.</param>
    internal Task<RawClient> ConnectAsync(string from = "127.0.0.1", SslProtocols? tls = null) =>
        RawClient.ConnectAsync(_server.BoundEndpoint!, IPAddress.Parse(from), tls, _clock);

    /// <param name="greet">False for a program from before protocol versions.</param>
    internal async Task<RawClient> ConnectMachineAsync(string machine, string from = "127.0.0.1", bool greet = true)
    {
        RawClient client = await ConnectAsync(from);
        if (greet) await client.GreetAsync();
        await client.HandshakeAsync(machine, _world.KeyOf(machine));
        return client;
    }

    internal async Task<RawClient> AdministratorAsync(string password)
    {
        RawClient admin = await ConnectMachineAsync("QUAY-CU");
        LoginResponse login = await admin.LoginAsync("quantri", password);
        return login.IsSuccess ? admin : throw new InvalidOperationException("Administrator login: " + login.ErrorCode);
    }

    Task IPasswordResetCodeSender.SendAsync(string email, string otp, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        lock (_otps) { _otps[email] = otp; _world.Otps.Add(otp); }
        return Task.CompletedTask;
    }

    internal async Task<string> WaitForOtpAsync(string email)
    {
        for (int i = 0; i < 100; i++)
        {
            lock (_otps) if (_otps.TryGetValue(email, out string? otp)) return otp;
            await Task.Delay(50);
        }
        throw new TimeoutException("No reset code was sent.");
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _running;
        await Task.Delay(100);
        _protector.Dispose();
        _certificate?.Dispose();
        _stop.Dispose();
    }

    private static X509Certificate2 CreateCertificate()
    {
        using RSA key = RSA.Create(2048);
        using X509Certificate2 made = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.UserKeySet);
    }

    internal static async Task DropDatabaseAsync(string connection)
    {
        SqlConnection.ClearAllPools();
        var builder = new SqlConnectionStringBuilder(connection);
        string name = builder.InitialCatalog;
        builder.InitialCatalog = "master";
        await using var open = new SqlConnection(builder.ConnectionString);
        await open.OpenAsync();
        string quoted = "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
        await using SqlCommand command = open.CreateCommand();
        command.CommandText =
            $"IF DB_ID(@n) IS NOT NULL BEGIN ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {quoted}; END";
        command.Parameters.AddWithValue("@n", name);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>Speaks the frame protocol directly, without the checks of the desktop client.</summary>
internal sealed class RawClient : IAsyncDisposable
{
    internal static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly TcpClient _tcp;
    private readonly Stream _stream;
    private readonly TimeProvider _clock;

    internal VerifiedMachine? Machine { get; private set; }

    /// <summary>Written on every message that does not carry a version of its own.</summary>
    internal int? Version { get; set; }

    private RawClient(TcpClient tcp, Stream stream, TimeProvider clock) => (_tcp, _stream, _clock) = (tcp, stream, clock);

    internal static async Task<RawClient> ConnectAsync(IPEndPoint server, IPAddress from, SslProtocols? tls, TimeProvider clock)
    {
        var tcp = new TcpClient(new IPEndPoint(from, 0));
        try
        {
            await tcp.ConnectAsync(server);
            Stream stream = tcp.GetStream();
            if (tls is { } protocols and not SslProtocols.None)
            {
                // The certificate was made a moment ago by the test itself.
                var secure = new SslStream(stream, false, (_, _, _, _) => true);
                await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = protocols
                });
                stream = secure;
            }
            return new RawClient(tcp, stream, clock);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    internal async Task GreetAsync(string? program = "1.1.0")
    {
        ProtocolHelloResponse hello = await SendAsync<ProtocolHelloResponse>(NetworkMessageTypes.ProtocolHello,
            new ProtocolHelloRequest(1, ProtocolVersions.Current, program, ProtocolCapabilities.All));
        Version = hello.IsSuccess ? hello.Version : throw new InvalidOperationException("Greeting: " + hello.ErrorCode);
    }

    internal async Task HandshakeAsync(string machine, string keyBase64)
    {
        var begin = await SendAsync<SessionResult<MachineHandshakeChallenge>>(
            NetworkMessageTypes.MachineHandshakeBegin, new MachineHandshakeBeginRequest(machine));
        string proof = MachineHandshakeProof.ComputeBase64(Convert.FromBase64String(keyBase64), begin.Value!);
        var complete = await SendAsync<SessionResult<VerifiedMachine>>(
            NetworkMessageTypes.MachineHandshakeComplete, new MachineHandshakeCompleteRequest(begin.Value!.ChallengeId, proof));
        Machine = complete.Value ?? throw new InvalidOperationException("Handshake rejected: " + complete.ErrorCode);
    }

    internal Task<NetworkMessage> ExchangeAsync(string type, object payload) =>
        ExchangeAsync(TestServer.Message(type, payload));

    internal async Task<NetworkMessage> ExchangeAsync(NetworkMessage message)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        message = message with { ProtocolVersion = message.ProtocolVersion ?? Version };
        await FrameProtocol.SendAsync(_stream, message, limit.Token);
        return await FrameProtocol.ReceiveAsync(_stream, limit.Token, FrameProtocol.MaxResponseSize) ?? throw new IOException("Connection closed.");
    }

    /// <summary>Writes a frame that the shared library would refuse to send.</summary>
    internal async Task SendRawAsync(NetworkMessage message)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
        try { await _stream.WriteAsync(header); await _stream.WriteAsync(body); }
        catch (IOException) { /* closed after the header already */ }
    }

    internal async Task<T> SendAsync<T>(string type, object payload)
    {
        NetworkMessage reply = await ExchangeAsync(type, payload);
        return reply.Type == NetworkMessageTypes.Error
            ? throw new InvalidOperationException($"{type}: {CodeOf(reply)}")
            : reply.Data.Deserialize<T>(Web)!;
    }

    /// <summary>The error code of the reply, or null when the request was let through.</summary>
    internal async Task<string?> ErrorAsync(string type, object payload)
    {
        NetworkMessage reply = await ExchangeAsync(type, payload);
        return CodeOrNull(reply);
    }

    internal static string? CodeOrNull(NetworkMessage reply) =>
        reply.Type == NetworkMessageTypes.Error ? CodeOf(reply) : null;

    /// <summary>The detailed code; the one in the envelope is a coarser, common one.</summary>
    internal static string? CodeOf(NetworkMessage reply) => reply.Data.GetProperty("code").GetString();

    internal Task StatusAsync() => ExchangeAsync(NetworkMessageTypes.SetupGetStatus, new { });

    internal Task<LoginResponse> LoginAsync(string username, string password) =>
        SendAsync<LoginResponse>(NetworkMessageTypes.AuthLogin, new LoginRequest(username, password));

    internal Task<LoginResponse> SendCodeAsync(string code) =>
        SendAsync<LoginResponse>(NetworkMessageTypes.AuthLoginSecondFactor, new SecondFactorRequest(code));

    internal Task<StepUpResponse> StepUpAsync(string proof) =>
        SendAsync<StepUpResponse>(NetworkMessageTypes.AuthStepUp, new StepUpRequest(proof));

    internal Task<SessionResult<UsageSessionSummary>> StartSessionAsync() =>
        SendAsync<SessionResult<UsageSessionSummary>>(NetworkMessageTypes.SessionStart, new { });

    internal async Task<MachineHeartbeatAck> HeartbeatAsync() =>
        Value(await SendAsync<SessionResult<MachineHeartbeatAck>>(NetworkMessageTypes.MachineHeartbeat, new MachineHeartbeatRequest(_clock.GetUtcNow())));

    internal async Task<RemoteCommandPollResponse> PollAsync() =>
        Value(await SendAsync<SessionResult<RemoteCommandPollResponse>>(NetworkMessageTypes.MachineRemoteCommandPoll, new RemoteCommandPollRequest(_clock.GetUtcNow())));

    private static T Value<T>(SessionResult<T> result) where T : class =>
        result.Value ?? throw new InvalidOperationException($"{result.ErrorCode}: {result.Message}");

    /// <summary>True when the server ends the connection without being asked anything.</summary>
    internal async Task<bool> IsClosedWithinAsync(double seconds)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { return await _stream.ReadAsync(new byte[1], limit.Token) == 0; }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return true; }
    }

    public ValueTask DisposeAsync()
    {
        _stream.Dispose();
        _tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}
