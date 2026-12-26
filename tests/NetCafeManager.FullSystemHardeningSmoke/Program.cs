using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Database;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Administration;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Authentication.Registration;
using NetCafeManager.Server.Billing;
using NetCafeManager.Server.Customers;
using NetCafeManager.Server.Inventory;
using NetCafeManager.Server.Invoices;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Networking;
using NetCafeManager.Server.Sessions;
using NetCafeManager.Server.Sync;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

var JsonWeb = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var tests = new List<(string Name, Func<Task> Run)>();

void Add(string name, Action run) => tests.Add((name, () => { run(); return Task.CompletedTask; }));
void AddAsync(string name, Func<Task> run) => tests.Add((name, run));
void Check(bool ok, string message = "Assertion failed.")
{
    if (!ok) throw new InvalidOperationException(message);
}
T Throws<T>(Action run) where T : Exception
{
    try { run(); } catch (T ex) { return ex; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

// ============================================================================
// PART A: Deterministic In-Memory / Protocol / Crypto / Cloud Sync Tests
// ============================================================================

Add("MachineKeyProtector wraps AES-256-GCM bound to computer name AAD and blocks cross-machine replay", () =>
{
    byte[] master = RandomNumberGenerator.GetBytes(32);
    using var protector = new MachineKeyProtector(master);
    byte[] rawKey = RandomNumberGenerator.GetBytes(32);

    string wrapped = protector.ProtectKey("MAY-01", rawKey);
    Check(!wrapped.Contains(Convert.ToBase64String(rawKey), StringComparison.Ordinal));
    Check(protector.TryUnprotectKey("may-01", wrapped, out byte[] recovered));
    Check(CryptographicOperations.FixedTimeEquals(rawKey, recovered));

    // Replaying MAY-01's wrapped key under MAY-02 must fail authentication tag validation.
    Check(!protector.TryUnprotectKey("MAY-02", wrapped, out _));

    // Tampering a single bit must fail closed.
    byte[] tampered = Convert.FromBase64String(wrapped);
    tampered[^1] ^= 0x01;
    Check(!protector.TryUnprotectKey("MAY-01", Convert.ToBase64String(tampered), out _));

    protector.Dispose();
    Throws<ObjectDisposedException>(() => protector.ProtectKey("MAY-01", rawKey));
});

Add("Enrollment codes normalize formatting, hash deterministically per machine, and redact in DTO ToString", () =>
{
    using var protector = new MachineKeyProtector(RandomNumberGenerator.GetBytes(32));
    string code = MachineKeyProtector.GenerateEnrollmentCode();
    Check(code.Length == 19 && code[4] == '-' && code[9] == '-' && code[14] == '-');

    string normalized = MachineKeyProtector.NormalizeEnrollmentCode("  " + code.ToLowerInvariant() + " ");
    Check(normalized.Length == 16);

    string hash1 = protector.HashEnrollmentCode("MAY-01", normalized);
    string hash2 = protector.HashEnrollmentCode("may-01", normalized);
    string hashOtherMachine = protector.HashEnrollmentCode("MAY-02", normalized);
    Check(MachineKeyProtector.FixedTimeHashEquals(hash1, hash2));
    Check(!MachineKeyProtector.FixedTimeHashEquals(hash1, hashOtherMachine));

    var issued = new MachineEnrollmentIssuedDto(Guid.NewGuid(), 1, "MAY-01", code, DateTimeOffset.UtcNow);
    var completeReq = new CompleteMachineEnrollmentRequest("MAY-01", code);
    var completeRes = new MachineEnrollmentCompletedDto(1, "MAY-01", "SECRET_KEY_MARKER", 1);
    var initReq = new InitializeFirstAdminRequest("BOOT_MARKER", "admin", "a@b.test", "Admin", "Pass!1234", "Pass!1234", 10000m, "ADMIN-01");
    var initRes = new InitializeFirstAdminResponse(Guid.NewGuid(), "admin", 10000m, 1, "ADMIN-01", "ADMIN_KEY_MARKER");

    string combined = $"{issued} | {completeReq} | {completeRes} | {initReq} | {initRes}";
    foreach (string secret in new[] { code, "SECRET_KEY_MARKER", "BOOT_MARKER", "Pass!1234", "ADMIN_KEY_MARKER" })
    {
        Check(!combined.Contains(secret, StringComparison.Ordinal), $"Secret leaked in ToString: {secret}");
    }
});

Add("NetworkLogMetadata recognizes all Level 2 and Level 3 message types without leaking payloads", () =>
{
    string[] newTypes =
    [
        NetworkMessageTypes.SetupGetStatus,
        NetworkMessageTypes.SetupInitializeFirstAdmin,
        NetworkMessageTypes.MachineEnrollComplete,
        NetworkMessageTypes.AdminMachineCreateEnrollment,
        NetworkMessageTypes.AdminMachineRevokeKey,
        NetworkMessageTypes.AdminCloudSyncStatus
    ];

    foreach (string type in newTypes)
    {
        var msg = new NetworkMessage(
            Guid.NewGuid().ToString("N"),
            type,
            "SENSITIVE-PC",
            null,
            JsonSerializer.SerializeToElement(new { secret = "DO_NOT_LOG" }));
        string formatted = NetworkLogMetadata.Format(msg);
        Check(formatted.Contains($"type={type}", StringComparison.Ordinal), $"Type {type} marked UNKNOWN");
        Check(!formatted.Contains("SENSITIVE-PC", StringComparison.Ordinal));
        Check(!formatted.Contains("DO_NOT_LOG", StringComparison.Ordinal));
    }
});

Add("SupabaseSyncOptions enforces HTTPS (or loopback HTTP), paired credentials, and redaction", () =>
{
    Check(SupabaseSyncOptions.LoadOptional(_ => null) is null);

    Throws<InvalidOperationException>(() => SupabaseSyncOptions.LoadOptional(k =>
        k == "NETCAFE_SUPABASE_URL" ? "https://example.supabase.co" : null));

    Throws<InvalidOperationException>(() => SupabaseSyncOptions.LoadOptional(k => k switch
    {
        "NETCAFE_SUPABASE_URL" => "http://remote-insecure.example.com",
        "NETCAFE_SUPABASE_SERVICE_KEY" => "service-role-secret-key-123456",
        _ => null
    }));

    SupabaseSyncOptions? valid = SupabaseSyncOptions.LoadOptional(k => k switch
    {
        "NETCAFE_SUPABASE_URL" => "https://demo-project.supabase.co",
        "NETCAFE_SUPABASE_SERVICE_KEY" => "service-role-secret-key-123456",
        "NETCAFE_SUPABASE_SYNC_INTERVAL_SECONDS" => "10",
        "NETCAFE_SUPABASE_BATCH_SIZE" => "25",
        _ => null
    });
    Check(valid is not null && valid.PollInterval == TimeSpan.FromSeconds(10) && valid.BatchSize == 25);
    Check(!valid!.ToString().Contains("service-role-secret-key-123456", StringComparison.Ordinal));
});

AddAsync("SupabasePostgrestMachineSyncClient handles version-guarded RPC responses and isolates network outages", async () =>
{
    var options = new SupabaseSyncOptions(
        new Uri("http://127.0.0.1:54321/"),
        "test-supabase-service-role-key-0001",
        TimeSpan.FromSeconds(5),
        20);
    var handler = new FakeSupabaseHttpHandler();
    using var httpClient = new HttpClient(handler);
    using var syncClient = new SupabasePostgrestMachineSyncClient(options, httpClient);

    var payload = new MachineSyncEventPayload(
        1, "MAY-01", ComputerStatuses.InUse, MachineConnectionStatuses.Normal,
        StatusVersion: 5, "192.168.1.10", DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
    Guid eventId = Guid.NewGuid();

    // 1. Normal apply
    SupabaseSyncWriteResult applied = await syncClient.UpsertMachineStatusAsync(payload, eventId);
    Check(applied.IsSuccess && applied.WasApplied);
    Check(handler.LastIdempotencyKey == eventId.ToString("D"));
    Check(handler.CloudVersions[1] == 5);

    // 2. Out-of-order stale version (version 3 < version 5) must NOT overwrite cloud state
    var stalePayload = payload with { Status = ComputerStatuses.Available, StatusVersion = 3 };
    SupabaseSyncWriteResult stale = await syncClient.UpsertMachineStatusAsync(stalePayload, Guid.NewGuid());
    Check(stale.IsSuccess && !stale.WasApplied);
    Check(handler.CloudVersions[1] == 5 && handler.CloudStatuses[1] == ComputerStatuses.InUse);

    // 3. Simulated Internet outage returns graceful failure without throwing
    handler.SimulateOutage = true;
    SupabaseSyncWriteResult outage = await syncClient.UpsertMachineStatusAsync(
        payload with { StatusVersion = 6 }, Guid.NewGuid());
    Check(!outage.IsSuccess && !string.IsNullOrWhiteSpace(outage.ErrorSummary));

    Check(SupabaseOutboxSyncWorker.ComputeBackoff(1) == TimeSpan.FromSeconds(5));
    Check(SupabaseOutboxSyncWorker.ComputeBackoff(2) == TimeSpan.FromSeconds(10));
    Check(SupabaseOutboxSyncWorker.ComputeBackoff(10) == TimeSpan.FromSeconds(300));
});

AddAsync("SetupAndEnrollmentTcpHandler blocks logged-in contexts and malformed payloads", async () =>
{
    var handler = new SetupAndEnrollmentTcpHandler();
    var loggedInContext = new TcpConnectionContext
    {
        User = new AuthenticatedUser(Guid.NewGuid(), "client1", UserRole.Client, 0m),
        SessionToken = "active-token"
    };

    NetworkMessage? blocked = await handler.HandleAsync(
        new NetworkMessage(Guid.NewGuid().ToString("N"), NetworkMessageTypes.SetupGetStatus, null, null, JsonSerializer.SerializeToElement(new { })),
        loggedInContext,
        "127.0.0.1");
    Check(blocked is not null &&
          blocked.IsSuccess == false &&
          blocked.ErrorCode == "FORBIDDEN" &&
          blocked.Data.GetProperty("code").GetString() == "SETUP_SESSION_ACTIVE");

    var backupService = new SqlServerBackupRestoreService();
    bool badExtRejected = false;
    try
    {
        await backupService.BackupAsync("Server=localhost;Database=Test;", "invalid.txt");
    }
    catch (ArgumentException)
    {
        badExtRejected = true;
    }
    Check(badExtRejected);
});

// ============================================================================
// PART B: Full End-to-End SQL Server + Real Multi-Client TCP + Backup/Restore
// Runs automatically whenever NETCAFE_FULL_TEST_DB_CONNECTION is provided.
// ============================================================================

string? testDbConnection = Environment.GetEnvironmentVariable("NETCAFE_FULL_TEST_DB_CONNECTION");
if (!string.IsNullOrWhiteSpace(testDbConnection))
{
    AddAsync("Full Level 1-4 SQL + TCP Multi-Client + Registration + Enrollment + Outbox + Backup/Restore", async () =>
    {
        var connBuilder = new SqlConnectionStringBuilder(testDbConnection);
        if (!connBuilder.InitialCatalog.Contains("test", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("NETCAFE_FULL_TEST_DB_CONNECTION database name must contain 'test'.");
        }

        string primaryDb = connBuilder.InitialCatalog;
        string restoredDb = primaryDb + "_restored";
        var masterBuilder = new SqlConnectionStringBuilder(testDbConnection) { InitialCatalog = "master" };

        await DropDatabaseIfExistsAsync(masterBuilder.ConnectionString, primaryDb);
        await DropDatabaseIfExistsAsync(masterBuilder.ConnectionString, restoredDb);

        string backupDir = await SqlServerBackupRestoreService.ResolveServerDefaultBackupDirectoryAsync(testDbConnection);
        string backupFile = Path.Combine(backupDir, $"netcafe_e2e_{Guid.NewGuid():N}.bak");
        try
        {
            // 1. Auto-initialize database (10 migrations)
            var initializer = new SqlServerDatabaseInitializer();
            DatabaseInitializationResult initResult = await initializer.InitializeAsync(
                new DatabaseSetupOptions(testDbConnection), CancellationToken.None);
            Check(initResult.IsSuccess && initResult.AppliedMigrations.Count == 11, initResult.Message);

            byte[] masterSecret = RandomNumberGenerator.GetBytes(32);
            using var keyProtector = new MachineKeyProtector(masterSecret);
            var keyProvider = new SqlServerMachineKeyProvider(testDbConnection, keyProtector);
            var hasher = new Pbkdf2PasswordHasher(Pbkdf2PasswordHasher.MinimumAcceptedIterations);
            var clock = new ManualClock();
            var otpSender = new CapturingSender();
            var resetSender = new StubResetSender();

            var sqlRegistrationRepo = new SqlServerRegistrationRepository(testDbConnection);
            AuthenticationServices authServices = AuthenticationSetup.CreateServicesForSqlServer(
                testDbConnection, resetSender, masterSecret, clock,
                Pbkdf2PasswordHasher.MinimumAcceptedIterations, sqlRegistrationRepo, otpSender);

            const string bootstrapCode = "BOOTSTRAP-2026-INIT";
            var setupService = new SystemSetupService(testDbConnection, keyProtector, bootstrapCode, hasher, clock);
            var enrollmentService = new MachineEnrollmentService(testDbConnection, keyProtector, clock);
            var fakeCloud = new FakeSupabaseHttpHandler { SimulateOutage = true };
            using var cloudHttp = new HttpClient(fakeCloud);
            var syncOptions = new SupabaseSyncOptions(new Uri("http://127.0.0.1:54321/"), "test-supabase-service-role-key-0001", TimeSpan.FromSeconds(2), 50);
            using var syncClient = new SupabasePostgrestMachineSyncClient(syncOptions, cloudHttp);
            var outboxWorker = new SupabaseOutboxSyncWorker(testDbConnection, syncClient, syncOptions, clock);

            var handshakes = new MachineHandshakeService(testDbConnection, keyProvider, clock);
            var heartbeats = new MachineHeartbeatService(testDbConnection, clock);
            var sessions = new UsageSessionService(testDbConnection, 10_000m, clock);
            var remoteCommands = new RemoteCommandService(testDbConnection, clock);
            var sessionHandler = new SessionTcpHandler(sessions, authServices.Authentication);
            var machineHandler = new MachineTcpHandler(handshakes, heartbeats, sessionHandler, remoteCommands, clock);
            var adminHandler = new AdminOperationsTcpHandler(
                new CustomerManagementService(testDbConnection, hasher),
                new HourPackageService(testDbConnection),
                new TopUpService(testDbConnection),
                new ProductInventoryService(testDbConnection),
                new InvoiceService(testDbConnection),
                new BalanceRefundService(testDbConnection),
                authServices.Authentication,
                new MachineAdministrationService(testDbConnection, clock),
                remoteCommands,
                new AdministrativeAuditService(testDbConnection),
                enrollmentService,
                outboxWorker.GetStatusSummaryAsync);

            var tcpServer = new TcpServer(
                IPAddress.Loopback,
                0,
                new AuthTcpHandler(authServices.Authentication),
                machineHandler,
                sessionHandler,
                new PasswordResetTcpHandler(authServices.PasswordReset),
                new ProductPurchaseTcpHandler(new ProductPurchaseService(testDbConnection), new ProductInventoryService(testDbConnection), authServices.Authentication),
                adminHandler,
                timeProvider: clock,
                heartbeatTimeout: TimeSpan.FromHours(2),
                registrationHandler: new RegistrationTcpHandler(authServices.Registration!, clock),
                setupHandler: new SetupAndEnrollmentTcpHandler(setupService, enrollmentService, 10_000m));

            using var serverCts = new CancellationTokenSource();
            Task serverTask = tcpServer.StartAsync(serverCts.Token);
            while (tcpServer.BoundEndpoint is null) await Task.Delay(15);
            int port = tcpServer.BoundEndpoint.Port;

            try
            {
                // 2. First Admin one-time bootstrap over real TCP (two concurrent requests -> exactly one succeeds)
                var bootstrapReq = new InitializeFirstAdminRequest(
                    bootstrapCode, "rootadmin", "root@netcafe.test", "Root Admin",
                    "AdminPass!2026", "AdminPass!2026", 12_000m, "ADMIN-PC");
                AdminResult<InitializeFirstAdminResponse>[] parallelBootstrap = await Task.WhenAll(
                    SendOnceAsync<InitializeFirstAdminRequest, AdminResult<InitializeFirstAdminResponse>>(port, NetworkMessageTypes.SetupInitializeFirstAdmin, bootstrapReq),
                    SendOnceAsync<InitializeFirstAdminRequest, AdminResult<InitializeFirstAdminResponse>>(port, NetworkMessageTypes.SetupInitializeFirstAdmin, bootstrapReq));
                Check(parallelBootstrap.Count(r => r.IsSuccess) == 1, "Exactly one first-admin bootstrap must succeed.");
                Check(parallelBootstrap.Count(r => !r.IsSuccess && r.ErrorCode == "SETUP_ALREADY_COMPLETED") == 1);
                string adminMachineKey = parallelBootstrap.Single(r => r.IsSuccess).Value!.AdminMachineKeyBase64;

                // 3. Connect Admin TCP client, handshake with DB-backed key, login, issue enrollments for MAY-01 and MAY-02
                await using var adminConn = await RawTcpClient.ConnectAndHandshakeAsync(port, "ADMIN-PC", adminMachineKey);
                LoginResponse adminLogin = await adminConn.SendAsync<LoginRequest, LoginResponse>(
                    NetworkMessageTypes.AuthLogin, new LoginRequest("rootadmin", "AdminPass!2026"));
                Check(adminLogin.IsSuccess && adminLogin.User?.Role == UserRole.Administrator);

                var enrollMay01 = await adminConn.SendAsync<CreateMachineEnrollmentRequest, AdminResult<MachineEnrollmentIssuedDto>>(
                    NetworkMessageTypes.AdminMachineCreateEnrollment, new CreateMachineEnrollmentRequest("MAY-01", 15));
                var enrollMay02 = await adminConn.SendAsync<CreateMachineEnrollmentRequest, AdminResult<MachineEnrollmentIssuedDto>>(
                    NetworkMessageTypes.AdminMachineCreateEnrollment, new CreateMachineEnrollmentRequest("MAY-02", 15));
                Check(enrollMay01.IsSuccess && enrollMay02.IsSuccess);

                // 4. Complete one-time enrollment for MAY-01 and MAY-02; verify reuse fails
                var completedMay01 = await SendOnceAsync<CompleteMachineEnrollmentRequest, SessionResult<MachineEnrollmentCompletedDto>>(
                    port, NetworkMessageTypes.MachineEnrollComplete, new CompleteMachineEnrollmentRequest("MAY-01", enrollMay01.Value!.EnrollmentCode));
                Check(completedMay01.IsSuccess);
                var reusedMay01 = await SendOnceAsync<CompleteMachineEnrollmentRequest, SessionResult<MachineEnrollmentCompletedDto>>(
                    port, NetworkMessageTypes.MachineEnrollComplete, new CompleteMachineEnrollmentRequest("MAY-01", enrollMay01.Value!.EnrollmentCode));
                Check(!reusedMay01.IsSuccess && reusedMay01.ErrorCode == "ENROLLMENT_INVALID_OR_EXPIRED");

                var completedMay02 = await SendOnceAsync<CompleteMachineEnrollmentRequest, SessionResult<MachineEnrollmentCompletedDto>>(
                    port, NetworkMessageTypes.MachineEnrollComplete, new CompleteMachineEnrollmentRequest("MAY-02", enrollMay02.Value!.EnrollmentCode));
                Check(completedMay02.IsSuccess);

                // 5. Real 3-step Client Registration over TCP on MAY-01 with SQL Server persistence
                await using var client01 = await RawTcpClient.ConnectAndHandshakeAsync(port, "MAY-01", completedMay01.Value!.MachineKeyBase64);
                var regOtpRes = await client01.SendAsync<RequestRegistrationOtpRequest, RegistrationResponse>(
                    RegistrationMessageTypes.RequestOtp, new RequestRegistrationOtpRequest("Nguyen Van Khach", "khach01", "khach01@netcafe.test"));
                Check(regOtpRes.IsSuccess && regOtpRes.RegistrationId is not null);
                string sentOtp = otpSender.Sent.Last().Otp;

                var regVerifyRes = await client01.SendAsync<VerifyRegistrationOtpRequest, RegistrationResponse>(
                    RegistrationMessageTypes.VerifyOtp, new VerifyRegistrationOtpRequest(regOtpRes.RegistrationId!.Value, sentOtp));
                Check(regVerifyRes.IsSuccess && regVerifyRes.VerificationToken is { Length: 64 });

                var regCompleteRes = await client01.SendAsync<CompleteRegistrationRequest, RegistrationResponse>(
                    RegistrationMessageTypes.Complete, new CompleteRegistrationRequest(regOtpRes.RegistrationId.Value, regVerifyRes.VerificationToken!, "ClientPass!123", "ClientPass!123"));
                Check(regCompleteRes.IsSuccess);

                // 6. Top-up + Client session (while Supabase is offline -> LAN unaffected!) + TCP Command Poll Lock + Key Revocation on MAY-02
                var savePkg = await adminConn.SendAsync<SaveHourPackageRequest, BillingResult<HourPackageSummary>>(
                    NetworkMessageTypes.AdminHourPackageSave, new SaveHourPackageRequest(null, "Goi 2 gio", 2, 24_000m, true));
                Check(savePkg.IsSuccess);

                await using (var db = new NetCafeDbContext(new DbContextOptionsBuilder<NetCafeDbContext>().UseSqlServer(testDbConnection).Options))
                {
                    Guid customerId = (await db.Accounts.SingleAsync(a => a.Username == "khach01")).Id;
                    var topUp = await adminConn.SendAsync<TopUpRequest, BillingResult<TopUpReceipt>>(
                        NetworkMessageTypes.AdminTopUp, new TopUpRequest(customerId, savePkg.Value!.Id, "E2E top-up", Guid.NewGuid()));
                    Check(topUp.IsSuccess && topUp.Value!.NewBalance == 24_000m);
                }

                // Trigger Outbox while cloud is offline: LAN still works, pending outbox > 0
                await outboxWorker.ProcessPendingBatchAsync();
                CloudSyncStatusSummary offlineCloud = await adminConn.SendAsync<CloudSyncStatusRequest, CloudSyncStatusSummary>(
                    NetworkMessageTypes.AdminCloudSyncStatus, new CloudSyncStatusRequest());
                Check(offlineCloud.IsConfigured && !offlineCloud.IsOnline && offlineCloud.PendingOutboxCount > 0);

                var clientLogin = await client01.SendAsync<LoginRequest, LoginResponse>(
                    NetworkMessageTypes.AuthLogin, new LoginRequest("khach01", "ClientPass!123"));
                Check(clientLogin.IsSuccess && clientLogin.User?.Role == UserRole.Client);

                var sessionStart = await client01.SendAsync<object, SessionResult<UsageSessionSummary>>(
                    NetworkMessageTypes.SessionStart, new { });
                Check(sessionStart.IsSuccess && sessionStart.Value is { HourlyRate: 12_000m });
                long startedSessionId = sessionStart.Value!.SessionId;

                var heartbeatRes = await client01.SendAsync<MachineHeartbeatRequest, SessionResult<MachineHeartbeatAck>>(
                    NetworkMessageTypes.MachineHeartbeat, new MachineHeartbeatRequest(clock.GetUtcNow()));
                Check(heartbeatRes.IsSuccess && heartbeatRes.Value?.BalanceStatus?.HasActiveSession == true);

                // Queue remote lock from Admin and poll over TCP on MAY-01
                var queueLock = await adminConn.SendAsync<QueueRemoteCommandRequest, AdminResult<RemoteCommandSummary>>(
                    NetworkMessageTypes.AdminRemoteCommandQueue, new QueueRemoteCommandRequest(completedMay01.Value.ComputerId, RemoteCommandTypes.LockComputer));
                Check(queueLock.IsSuccess);

                var pollRes = await client01.SendAsync<RemoteCommandPollRequest, SessionResult<RemoteCommandPollResponse>>(
                    NetworkMessageTypes.MachineRemoteCommandPoll, new RemoteCommandPollRequest(clock.GetUtcNow()));
                Check(pollRes.IsSuccess && pollRes.Value?.PendingCommand?.CommandType == RemoteCommandTypes.LockComputer);

                clock.Advance(TimeSpan.FromMinutes(30));
                var endRes = await client01.SendAsync<EndUsageSessionRequest, SessionResult<UsageSessionSummary>>(
                    NetworkMessageTypes.SessionEnd, new EndUsageSessionRequest(startedSessionId, "KhoaTuXa"));
                Check(endRes.IsSuccess);

                var ackRes = await client01.SendAsync<RemoteCommandResultRequest, SessionResult<RemoteCommandSummary>>(
                    NetworkMessageTypes.MachineRemoteCommandResult, new RemoteCommandResultRequest(pollRes.Value!.PendingCommand!.CommandId, true, null));
                Check(ackRes.IsSuccess && ackRes.Value!.Status == RemoteCommandStatuses.Succeeded);

                // Revoke MAY-02 key -> subsequent handshake with old key fails closed
                var revokeMay02 = await adminConn.SendAsync<RevokeMachineKeyRequest, AdminResult<MachineKeyRevokedDto>>(
                    NetworkMessageTypes.AdminMachineRevokeKey, new RevokeMachineKeyRequest(completedMay02.Value!.ComputerId, "Lost workstation"));
                Check(revokeMay02.IsSuccess);

                bool revokedRejected = false;
                try
                {
                    await using var rejectedClient = await RawTcpClient.ConnectAndHandshakeAsync(port, "MAY-02", completedMay02.Value.MachineKeyBase64);
                }
                catch (InvalidOperationException)
                {
                    revokedRejected = true;
                }
                Check(revokedRejected, "Revoked machine key must not authenticate.");

                // 7. Restore Internet -> Outbox worker syncs latest machine states to Supabase
                fakeCloud.SimulateOutage = false;
                clock.Advance(TimeSpan.FromMinutes(2));
                int synced = await outboxWorker.ProcessPendingBatchAsync();
                Check(synced > 0);
                CloudSyncStatusSummary onlineCloud = await adminConn.SendAsync<CloudSyncStatusRequest, CloudSyncStatusSummary>(
                    NetworkMessageTypes.AdminCloudSyncStatus, new CloudSyncStatusRequest());
                Check(onlineCloud.IsOnline && onlineCloud.PendingOutboxCount == 0);

                await client01.DisposeAsync();
                await adminConn.DisposeAsync();
                await Task.Delay(80);
            }
            finally
            {
                serverCts.Cancel();
                await serverTask;
            }

            // 8. Backup and restore into a separate verification database
            var backupRestore = new SqlServerBackupRestoreService();
            var backupRes = await backupRestore.BackupAsync(testDbConnection, backupFile);
            Check(backupRes.IsSuccess);

            var restoredBuilder = new SqlConnectionStringBuilder(testDbConnection) { InitialCatalog = restoredDb };
            var restoreRes = await backupRestore.RestoreAsync(restoredBuilder.ConnectionString, backupFile);
            Check(restoreRes.IsSuccess);

            await using var verifyDb = new NetCafeDbContext(
                new DbContextOptionsBuilder<NetCafeDbContext>().UseSqlServer(restoredBuilder.ConnectionString).Options);
            Check(await verifyDb.Accounts.CountAsync() == 2);
            var restoredCustomer = await verifyDb.Accounts.SingleAsync(a => a.Username == "khach01");
            Check(restoredCustomer.Balance == 18_000m && restoredCustomer.EmailVerified);
        }
        finally
        {
            try { if (File.Exists(backupFile)) File.Delete(backupFile); } catch { /* SQL backup dir may be owned by MSSQLSERVER */ }
            await DropDatabaseIfExistsAsync(masterBuilder.ConnectionString, primaryDb);
            await DropDatabaseIfExistsAsync(masterBuilder.ConnectionString, restoredDb);
        }
    });
}
else
{
    Console.WriteLine("INFO: NETCAFE_FULL_TEST_DB_CONNECTION not set; skipping live SQL E2E block (unit/protocol/cloud-sync tests active).");
}

int failed = 0;
foreach ((string name, Func<Task> run) in tests)
{
    try
    {
        await run();
        Console.WriteLine("PASS " + name);
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
    }
}

Console.WriteLine($"FullSystemHardeningSmoke: {tests.Count - failed}/{tests.Count} passed.");
return failed == 0 ? 0 : 1;

async Task<TResponse> SendOnceAsync<TRequest, TResponse>(int port, string type, TRequest payload)
{
    await using var raw = await RawTcpClient.ConnectOnlyAsync(port);
    return await raw.SendAsync<TRequest, TResponse>(type, payload);
}

static async Task DropDatabaseIfExistsAsync(string masterConnectionString, string dbName)
{
    await using var conn = new SqlConnection(masterConnectionString);
    await conn.OpenAsync();
    string quoted = "[" + dbName.Replace("]", "]]", StringComparison.Ordinal) + "]";
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"""
        IF DB_ID(@Name) IS NOT NULL
        BEGIN
            ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
            DROP DATABASE {quoted};
        END;
        """;
    cmd.Parameters.AddWithValue("@Name", dbName);
    await cmd.ExecuteNonQueryAsync();
}

internal sealed class StubResetSender : IPasswordResetCodeSender
{
    public Task SendAsync(string email, string otp, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

internal sealed class FakeSupabaseHttpHandler : HttpMessageHandler
{
    public bool SimulateOutage { get; set; }
    public string? LastIdempotencyKey { get; private set; }
    public Dictionary<int, long> CloudVersions { get; } = [];
    public Dictionary<int, string> CloudStatuses { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (SimulateOutage)
        {
            throw new HttpRequestException("Simulated Internet outage.");
        }

        LastIdempotencyKey = request.Headers.TryGetValues("X-Idempotency-Key", out var values)
            ? values.SingleOrDefault()
            : null;

        string json = await request.Content!.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(json);
        int computerId = doc.RootElement.GetProperty("p_computer_id").GetInt32();
        long version = doc.RootElement.GetProperty("p_status_version").GetInt64();
        string status = doc.RootElement.GetProperty("p_status").GetString() ?? "";

        bool applied = false;
        if (!CloudVersions.TryGetValue(computerId, out long current) || version > current)
        {
            CloudVersions[computerId] = version;
            CloudStatuses[computerId] = status;
            applied = true;
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(applied ? "true" : "false", Encoding.UTF8, "application/json")
        };
    }
}

internal sealed class RawTcpClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;

    private RawTcpClient(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
    }

    public static async Task<RawTcpClient> ConnectOnlyAsync(int port)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        return new RawTcpClient(tcp);
    }

    public static async Task<RawTcpClient> ConnectAndHandshakeAsync(int port, string machineName, string keyBase64)
    {
        RawTcpClient client = await ConnectOnlyAsync(port);
        try
        {
            var begin = await client.SendAsync<MachineHandshakeBeginRequest, SessionResult<MachineHandshakeChallenge>>(
                NetworkMessageTypes.MachineHandshakeBegin, new MachineHandshakeBeginRequest(machineName));
            if (!begin.IsSuccess || begin.Value is null)
                throw new InvalidOperationException("Handshake begin rejected.");

            byte[] key = Convert.FromBase64String(keyBase64);
            string proof = MachineHandshakeProof.ComputeBase64(key, begin.Value);
            CryptographicOperations.ZeroMemory(key);

            var complete = await client.SendAsync<MachineHandshakeCompleteRequest, SessionResult<VerifiedMachine>>(
                NetworkMessageTypes.MachineHandshakeComplete, new MachineHandshakeCompleteRequest(begin.Value.ChallengeId, proof));
            if (!complete.IsSuccess || complete.Value is null)
                throw new InvalidOperationException("Handshake complete rejected.");

            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public async Task<TResponse> SendAsync<TRequest, TResponse>(string type, TRequest payload)
    {
        string id = Guid.NewGuid().ToString("N");
        var msg = new NetworkMessage(id, type, null, null, JsonSerializer.SerializeToElement(payload, WebJson));
        await FrameProtocol.SendAsync(_stream, msg);
        NetworkMessage? reply = await FrameProtocol.ReceiveAsync(_stream)
            ?? throw new IOException("Connection closed prematurely.");
        if (reply.Type == NetworkMessageTypes.Error)
        {
            throw new InvalidOperationException($"Server error {reply.ErrorCode}");
        }

        return reply.Data.Deserialize<TResponse>(WebJson)
            ?? throw new InvalidDataException("Cannot deserialize TCP response.");
    }

    public ValueTask DisposeAsync()
    {
        _stream.Dispose();
        _tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}
