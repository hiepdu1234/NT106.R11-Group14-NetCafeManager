using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Database;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Customers;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

// Security rules of the server (P0 and P1 of the workstation administration plan): machine
// type, one authorization gate, limits, revocation, TLS profile, login audit, protocol
// version and two-factor login. Every scenario runs against the real TcpServer over TCP and
// SQL Server.
string connection = Environment.GetEnvironmentVariable("NETCAFE_SECURITY_TEST_DB_CONNECTION")
    ?? throw new InvalidOperationException("Set NETCAFE_SECURITY_TEST_DB_CONNECTION to an empty test database.");
string database = new SqlConnectionStringBuilder(connection).InitialCatalog;
if (!database.Contains("test", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException("The database name must contain 'test'.");
}

TextWriter screen = Console.Out;
var serverLog = new StringWriter();
Console.SetOut(TextWriter.Synchronized(serverLog));
// The same in the log file, so that the last scenario can search both for secrets.
string logFolder = Directory.CreateTempSubdirectory("NetCafeManager-Log-").FullName;
var logFile = new LogFile(new LogOptions { Directory = logFolder, MaximumLinesPerMinute = int.MaxValue });
ServerLog.File = logFile;
int failed = 0, passed = 0;

// "policy", "second-factor", "operations", "update" or "log" runs one part, so that all can run
// at once on databases of their own.
string? only = args.FirstOrDefault();
string part = "all";

void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

async Task Run(string name, Func<Task> scenario)
{
    if (only is not null && part != "all" && part != only) return;
    var elapsed = Stopwatch.StartNew();
    try
    {
        await scenario().WaitAsync(TimeSpan.FromSeconds(60));
        passed++;
        screen.WriteLine($"PASS {name} ({elapsed.Elapsed.TotalSeconds:0.0}s)");
    }
    catch (Exception ex)
    {
        failed++;
        screen.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
    }
}

const string AdminPassword = "QuanTri!2026";
const string CustomerPassword = "KhachHang!2026";
var world = new World(connection);
await TestServer.DropDatabaseAsync(connection);
try
{
    // ------------------------------------------------------------------ migration 009
    await Run("Migration 009: machines used by customers become Client, the others stay undecided", async () =>
    {
        await world.CreateOldDatabaseAsync(AdminPassword, CustomerPassword);
        DatabaseInitializationResult upgraded = await new SqlServerDatabaseInitializer().InitializeAsync(
            new DatabaseSetupOptions(connection), CancellationToken.None);
        Check(upgraded.IsSuccess && upgraded.AppliedMigrations.Count == 3, upgraded.Message);
        Check(await world.DeviceTypeAsync("MAY-CU") == "Client", "MAY-CU has customer sessions and must be Client.");
        Check(await world.DeviceTypeAsync("QUAY-CU") is null, "QUAY-CU must stay undecided.");
    });

    // ------------------------------------------------------------------ gate
    part = "policy";
    await Run("Gate: every message type has a rule, replies and unknown types are refused", async () =>
    {
        var gate = new AuthorizationGate(authentication: null);
        string[] replies = [NetworkMessageTypes.CommandResult, NetworkMessageTypes.Error];
        foreach (string type in World.AllMessageTypes())
        {
            Check(AuthorizationGate.AccessRules.ContainsKey(type) != replies.Contains(type), $"Missing or wrong rule: {type}");
        }

        foreach (string type in replies.Append("ADMIN_NEW_FEATURE").Append("admin_customer_list").Append(""))
        {
            NetworkMessage? reply = await gate.CheckAsync(TestServer.Message(type, new { }), new TcpConnectionContext());
            Check(reply is not null && RawClient.CodeOf(reply) == "E001", $"Type '{type}' must be refused by default.");
        }
    });

    await Run("Gate: all message types against every kind of connection", async () =>
    {
        await using var server = await TestServer.StartAsync(world);
        var gate = new AuthorizationGate(server.Services.Authentication);
        var now = DateTimeOffset.UtcNow;
        TcpConnectionContext Context(string? deviceType, UserRole? role, bool machine = true, int hours = 8, bool revoked = false)
        {
            var context = new TcpConnectionContext();
            if (machine)
                context.VerifiedMachine = new VerifiedMachine(1, "MAY-CU", now, now.AddHours(hours), deviceType);
            if (role is { } value)
            {
                var account = new UserAccount { Id = Guid.NewGuid(), Username = "u", Role = value, PasswordHash = new("x", 1, "", ""), IsActive = true };
                context.SessionToken = server.Services.Sessions.Create(account, now).Token;
                context.User = new AuthenticatedUser(account.Id, "u", value, 0m);
                if (revoked) server.Services.Sessions.RevokeAllForUser(account.Id);
            }
            return context;
        }

        // Expected levels are written down again here from the names, not read from the gate.
        static int Level(string type) => type switch
        {
            _ when type.StartsWith("SETUP_", StringComparison.Ordinal) || type.StartsWith("MACHINE_HANDSHAKE_", StringComparison.Ordinal) => 0,
            "MACHINE_ENROLL_COMPLETE" or "AUTH_FORGOT_PASSWORD" or "AUTH_VERIFY_OTP" or "AUTH_RESET_PASSWORD" or "AUTH_LOGOUT" or "PROTOCOL_HELLO" => 0,
            "ADMIN_BLOCK_POLICY_SAVE" or "ADMIN_BLOCK_POLICY_TOGGLE" or "ADMIN_REMOTE_COMMAND_QUEUE" or "ADMIN_UPDATE_START" or
                "ADMIN_TWO_FACTOR_BEGIN" or "ADMIN_TWO_FACTOR_DISABLE" or "ADMIN_TWO_FACTOR_NEW_RECOVERY_CODES" => 4,
            "AUTH_STEP_UP" => 3,
            _ when type.StartsWith("ADMIN_", StringComparison.Ordinal) => 3,
            _ when type.StartsWith("SESSION_", StringComparison.Ordinal) || type.StartsWith("PRODUCT_", StringComparison.Ordinal) => 2,
            _ => 1
        };
        TcpConnectionContext SteppedUp(TcpConnectionContext context, int minutes)
        {
            context.SteppedUpUntil = now.AddMinutes(minutes);
            return context;
        }
        var kinds = new (string Name, TcpConnectionContext Context, int Highest)[]
        {
            ("nothing proved", Context(null, null, machine: false), 0),
            ("login without machine", Context(null, UserRole.Administrator, machine: false), 0),
            ("machine proof expired", Context("Administration", UserRole.Administrator, hours: 0), 0),
            ("machine only", Context("Client", null), 1),
            ("login revoked", Context("Administration", UserRole.Administrator, revoked: true), 1),
            ("customer on client machine", Context("Client", UserRole.Client), 2),
            ("administrator on admin machine", Context("Administration", UserRole.Administrator), 3),
            ("administrator asked again long ago", SteppedUp(Context("Administration", UserRole.Administrator), -1), 3),
            ("administrator just asked again", SteppedUp(Context("Administration", UserRole.Administrator), 5), 4),
            ("customer, however marked", SteppedUp(Context("Client", UserRole.Client), 5), 2),
            ("customer on admin machine", Context("Administration", UserRole.Client), 1),
            ("administrator on client machine", Context("Client", UserRole.Administrator), 1)
        };
        foreach (string type in AuthorizationGate.AccessRules.Keys)
        {
            foreach (var (name, context, highest) in kinds)
            {
                bool allowed = await gate.CheckAsync(TestServer.Message(type, new { }), context) is null;
                Check(allowed == Level(type) <= highest, $"{type} for '{name}': allowed={allowed}");
            }
        }
    });

    await Run("Gate over TCP: a customer reaches no administrator or command function", async () =>
    {
        await using var server = await TestServer.StartAsync(world);
        await using RawClient customer = await server.ConnectMachineAsync("MAY-CU");
        foreach (string type in World.AllMessageTypes().Where(type => type.StartsWith("ADMIN_", StringComparison.Ordinal)))
            Check(await customer.ErrorAsync(type, new { }) == "ADMIN_AUTHORIZATION_REQUIRED", $"{type} before login");
        Check((await customer.LoginAsync("khach-cu", CustomerPassword)).IsSuccess, "Customer login failed.");
        foreach (string type in World.AllMessageTypes().Where(type => type.StartsWith("ADMIN_", StringComparison.Ordinal)))
            Check(await customer.ErrorAsync(type, new { }) == "ADMIN_AUTHORIZATION_REQUIRED", $"{type} as customer");
        await using RawClient stranger = await server.ConnectAsync();
        foreach (string type in new[] { "AUTH_LOGIN", "SESSION_START", "PRODUCT_LIST", "MACHINE_REMOTE_COMMAND_POLL", "MACHINE_PROCESS_REPORT", "MACHINE_UPDATE_CHECK", "MACHINE_UPDATE_DOWNLOAD", "REGISTER_REQUEST_OTP", "NO_SUCH_TYPE" })
            Check(await stranger.ErrorAsync(type, new { }) is not null, $"{type} without a machine");
    });

    await Run("Messages: another machine's name, too long fields and too large frames are refused", async () =>
    {
        await using var server = await TestServer.StartAsync(world);
        await using RawClient client = await server.ConnectMachineAsync("MAY-CU");
        Check((await client.LoginAsync("khach-cu", CustomerPassword)).IsSuccess, "Customer login failed.");
        async Task<string?> As(string? machineId, string type) =>
            RawClient.CodeOrNull(await client.ExchangeAsync(TestServer.Message(type, new { }) with { MachineId = machineId }));
        foreach (string type in new[] { NetworkMessageTypes.ProductList, NetworkMessageTypes.MachineRemoteCommandPoll, NetworkMessageTypes.SessionGetActive })
        {
            Check(await As("QUAY-CU", type) == "MACHINE_ID_MISMATCH", $"{type} for another machine");
            Check(await As("may-cu", type) != "MACHINE_ID_MISMATCH" && await As(null, type) != "MACHINE_ID_MISMATCH", $"{type} for the own machine");
        }

        foreach (Func<NetworkMessage, NetworkMessage> change in new Func<NetworkMessage, NetworkMessage>[]
                 {
                     message => message with { Id = new string('a', 65) },
                     message => message with { Type = new string('A', 65) },
                     message => message with { MachineId = new string('M', 65) },
                     message => message with { Data = JsonSerializer.SerializeToElement(new string('x', FrameProtocol.MaxPayloadSize)) }
                 })
        {
            await using RawClient hostile = await server.ConnectAsync();
            await hostile.SendRawAsync(change(TestServer.Message(NetworkMessageTypes.SetupGetStatus, new { })));
            Check(await hostile.IsClosedWithinAsync(3), "A malformed message was accepted.");
        }
        Check((await client.HeartbeatAsync()).ComputerId > 0, "The other connections must live on.");
    });

    await Run("Commands: one without an answer expires, blocks nothing and is never delivered later", async () =>
    {
        await world.AddMachineAsync("MAY-LENH", MachineDeviceTypes.Client);
        var clock = new ManualClock();
        var (actor, machine) = await world.CommandPartiesAsync("quantri", "MAY-LENH", clock.GetUtcNow());
        var commands = new RemoteCommandService(connection, clock);
        async Task<AdminResult<RemoteCommandSummary>> Queue(string type) => await commands.QueueAsync(actor, new QueueRemoteCommandRequest(machine.ComputerId, type));
        async Task<RemoteCommandSummary> Row(Guid id) => (await commands.ListAsync(actor, machine.ComputerId)).Single(row => row.CommandId == id);

        // the machine is off: a shutdown must not run when somebody turns it on tomorrow
        Guid shutdown = (await Queue(RemoteCommandTypes.ShutdownComputer)).Value!.CommandId;
        clock.Advance(TimeSpan.FromSeconds(110));
        Check((await Queue(RemoteCommandTypes.LockComputer)).ErrorCode == "COMMAND_ALREADY_PENDING", "A live command must block the next one.");
        clock.Advance(TimeSpan.FromSeconds(20));
        RemoteCommandSummary row = await Row(shutdown);
        Check(row is { Status: RemoteCommandStatuses.Failed, ErrorCode: "HET_HAN", CompletedAt: not null } && row.AdministratorUsername == "quantri", "History must show the expiry and who sent it.");
        Check(await commands.TakePendingAsync(machine) is null, "An expired command was delivered.");

        // delivered, carried out, but the answer came late
        Guid locked = (await Queue(RemoteCommandTypes.LockComputer)).Value!.CommandId;
        Check((await commands.TakePendingAsync(machine))?.CommandId == locked, "The next command must be delivered.");
        clock.Advance(TimeSpan.FromMinutes(3));
        Check(await commands.TakePendingAsync(machine) is null && (await Row(locked)).ErrorCode == "HET_HAN", "A delivered command must expire too.");
        var late = await commands.CompleteAsync(machine, new RemoteCommandResultRequest(locked, true, null));
        Check(late.Value is { Status: RemoteCommandStatuses.Succeeded, ErrorCode: null } && await world.MachineStatusAsync("MAY-LENH") == "Khoa", "The late result must count.");
        await commands.CompleteAsync(machine, new RemoteCommandResultRequest(locked, false, "X"));
        Check((await Row(locked)).Status == RemoteCommandStatuses.Succeeded, "A repeated result must change nothing.");
    });

    await Run("Keys: two machines cannot share one key", () =>
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        _ = new DictionaryMachineKeyProvider(new Dictionary<string, byte[]> { ["A"] = key, ["B"] = RandomNumberGenerator.GetBytes(32) });
        try { _ = new DictionaryMachineKeyProvider(new Dictionary<string, byte[]> { ["A"] = key, ["B"] = key.ToArray() }); }
        catch (ArgumentException) { return Task.CompletedTask; }
        throw new InvalidOperationException("A shared key was accepted.");
    });

    // ------------------------------------------------------------------ machine type
    await Run("Machine type: comes from the database, wrong role is refused and leaves no login behind", async () =>
    {
        await using var server = await TestServer.StartAsync(world);
        await using RawClient client = await server.ConnectMachineAsync("MAY-CU");
        Check(client.Machine!.DeviceType == "Client", "Handshake must return the stored type.");
        LoginResponse refused = await client.LoginAsync("quantri", AdminPassword);
        Check(!refused.IsSuccess && refused.ErrorCode == "AUTH_DEVICE_TYPE_MISMATCH" && refused.SessionToken is null, "Administrator got in on a client machine.");
        Check(await client.ErrorAsync(NetworkMessageTypes.AdminMachineList, new { }) == "ADMIN_AUTHORIZATION_REQUIRED", "The refused login still works.");
    });

    await Run("Machine type: an undecided machine is fixed by its first administrator action", async () =>
    {
        await using var server = await TestServer.StartAsync(world);
        await using RawClient admin = await server.ConnectMachineAsync("QUAY-CU");
        Check(admin.Machine!.DeviceType is null, "QUAY-CU must start undecided.");
        Check((await admin.LoginAsync("quantri", AdminPassword)).IsSuccess, "Administrator login failed.");
        Check(await world.DeviceTypeAsync("QUAY-CU") is null, "A login alone must not decide.");
        Check(await admin.ErrorAsync(NetworkMessageTypes.AdminMachineList, new { }) is null, "Administrator request failed.");
        Check(await world.DeviceTypeAsync("QUAY-CU") == "Administration", "The first administrator action must decide.");
        await using RawClient customer = await server.ConnectMachineAsync("QUAY-CU");
        Check((await customer.LoginAsync("khach-cu", CustomerPassword)).ErrorCode == "AUTH_DEVICE_TYPE_MISMATCH", "A customer got in on the administration machine.");
    });

    await Run("Machine type: an undecided machine is fixed by its first customer session", async () =>
    {
        await using var server = await TestServer.StartAsync(world);
        await world.AddMachineAsync("MAY-CHUA-RO", null);
        await using RawClient customer = await server.ConnectMachineAsync("MAY-CHUA-RO");
        Check((await customer.LoginAsync("khach-cu", CustomerPassword)).IsSuccess, "Customer login failed.");
        Check((await customer.StartSessionAsync()).IsSuccess, "Session did not start.");
        Check(await world.DeviceTypeAsync("MAY-CHUA-RO") == "Client", "The first session must decide.");
    });

    await Run("Machine type: chosen with the pairing code, kept when paired again, last admin machine protected", async () =>
    {
        await using var server = await TestServer.StartAsync(world);
        await using RawClient admin = await server.AdministratorAsync(AdminPassword);
        async Task<AdminResult<MachineEnrollmentIssuedDto>> Issue(string name, string? type) =>
            await admin.SendAsync<AdminResult<MachineEnrollmentIssuedDto>>(NetworkMessageTypes.AdminMachineCreateEnrollment, new CreateMachineEnrollmentRequest(name, 15, type));
        async Task<string?> Pair(string name, string? type)
        {
            AdminResult<MachineEnrollmentIssuedDto> issued = await Issue(name, type);
            Check(issued.IsSuccess, issued.Message);
            await using RawClient fresh = await server.ConnectAsync();
            var paired = await fresh.SendAsync<SessionResult<MachineEnrollmentCompletedDto>>(NetworkMessageTypes.MachineEnrollComplete, new CompleteMachineEnrollmentRequest(name, issued.Value!.EnrollmentCode));
            Check(paired.IsSuccess && paired.Value!.DeviceType == await world.DeviceTypeAsync(name), "Reply and database differ.");
            return paired.Value!.DeviceType;
        }

        Check((await Issue("QUAY-CU", "Client")).ErrorCode == "ENROLLMENT_LAST_ADMIN_MACHINE", "The last administration machine was given away.");
        Check((await Issue("MAY-SAI", "Server")).ErrorCode == "ENROLLMENT_INVALID_DEVICE_TYPE", "Unknown type accepted.");
        Check(await Pair("MAY-10", null) == "Client", "A new machine must be Client.");
        Check(await Pair("QUAY-2", "Administration") == "Administration", "Chosen type ignored.");
        Check(await Pair("QUAY-2", null) == "Administration", "Pairing again must keep the type.");
        Check(await Pair("QUAY-2", "Client") == "Client", "With another administration machine the change is allowed.");

        // The way back from the server console: --set-machine-type.
        var console = new MachineDeviceTypeService(connection);
        Check(await console.SetByNameAsync("QUAY-2", "Administration") && await world.DeviceTypeAsync("QUAY-2") == "Administration", "The console did not set the type.");
        Check(!await console.SetByNameAsync("KHONG-CO", "Client"), "An unknown machine was reported as set.");
    });

    // ------------------------------------------------------------------ login limits and audit
    await Run("Login limits: five failures block the account at one address only; administrator logins are in the log", async () =>
    {
        await using var server = await TestServer.StartAsync(world);
        await using RawClient bad = await server.ConnectMachineAsync("QUAY-CU", "127.0.0.21");
        var wrong = Stopwatch.StartNew();
        for (int i = 0; i < 5; i++)
            Check((await bad.LoginAsync("quantri", "SaiMatKhau!" + i)).ErrorCode == "AUTH_INVALID_CREDENTIALS", $"Attempt {i + 1}");
        LoginResponse blocked = await bad.LoginAsync("quantri", AdminPassword);
        Check(blocked.ErrorCode == "AUTH_RATE_LIMITED", $"The sixth attempt must be blocked, got {blocked.ErrorCode}.");
        Check((await bad.LoginAsync("quantri", AdminPassword)).ErrorCode == "AUTH_RATE_LIMITED", "Still blocked.");
        Check(wrong.Elapsed.TotalSeconds > 3.5, $"Five wrong passwords took only {wrong.Elapsed.TotalSeconds:0.0} s; the delay must grow.");

        await using RawClient good = await server.ConnectMachineAsync("QUAY-CU", "127.0.0.22");
        Check((await good.LoginAsync("quantri", AdminPassword)).IsSuccess, "Another address must not be blocked.");

        // Names that do not exist behave the same, so a block says nothing about an account.
        await using RawClient guess = await server.ConnectMachineAsync("MAY-CU", "127.0.0.23");
        for (int i = 0; i < 5; i++) await guess.LoginAsync("khong-co-that", "SaiMatKhau!" + i);
        Check((await guess.LoginAsync("khong-co-that", "SaiMatKhau!9")).ErrorCode == "AUTH_RATE_LIMITED", "Unknown names must be limited too.");
        for (int i = 0; i < 15; i++) await guess.LoginAsync("ten-khac-" + i, "SaiMatKhau!0");
        Check((await guess.LoginAsync("khach-cu", CustomerPassword)).ErrorCode == "AUTH_RATE_LIMITED", "Twenty failures must block the address.");

        var log = await good.SendAsync<List<AdministrativeAuditSummary>>(NetworkMessageTypes.AdminAuditList, new { });
        var logins = log.Where(row => row.Action == NetworkMessageTypes.AuthLogin).ToList();
        var fromBad = logins.Where(row => row.Description.Contains("127.0.0.21", StringComparison.Ordinal)).ToList();
        Check(fromBad.Count == 5 && fromBad.All(row => !row.Succeeded), $"Five stored failures expected, got {fromBad.Count}; blocked attempts must not be stored.");
        Check(fromBad.Count(row => row.Description.Contains("tạm chặn", StringComparison.Ordinal)) == 1, "The blocking attempt must say so.");
        Check(logins.Any(row => row.Succeeded && row.SourceMachine == "QUAY-CU" && row.Description.Contains("127.0.0.22", StringComparison.Ordinal)), "Successful login with source machine missing.");
        Check(logins.Any(row => !row.Succeeded && row.SourceMachine == "MAY-CU" && row.Description.Contains("không phải máy quản trị", StringComparison.Ordinal)), "Refusal because of the machine type missing.");
    });

    await Run("Login limits: a success clears the account at that address, the window ends after 15 minutes", async () =>
    {
        var clock = new ManualClock();
        await using var server = await TestServer.StartAsync(world, clock: clock);
        await using RawClient client = await server.ConnectMachineAsync("MAY-CU", "127.0.0.31");
        for (int i = 0; i < 4; i++) await client.LoginAsync("khach-cu", "SaiMatKhau!" + i);
        Check((await client.LoginAsync("khach-cu", CustomerPassword)).IsSuccess, "Four failures must not block.");
        for (int i = 0; i < 5; i++) await client.LoginAsync("khach-cu", "SaiMatKhau!" + i);
        Check((await client.LoginAsync("khach-cu", CustomerPassword)).ErrorCode == "AUTH_RATE_LIMITED", "Five failures must block.");
        clock.Advance(TimeSpan.FromMinutes(15.1));
        Check((await client.LoginAsync("khach-cu", CustomerPassword)).IsSuccess, "The block must end.");
    });

    // ------------------------------------------------------------------ revocation
    await Run("Locking an account ends its session at once and tells the customer; the machine stays connected", async () =>
    {
        await using var server = await TestServer.StartAsync(world);
        Guid id = await world.AddCustomerAsync("khach-khoa", CustomerPassword, 50_000m);
        await using RawClient customer = await server.ConnectMachineAsync("MAY-CU");
        Check((await customer.LoginAsync("khach-khoa", CustomerPassword)).IsSuccess, "Login failed.");
        SessionResult<UsageSessionSummary> started = await customer.StartSessionAsync();
        Check(started.IsSuccess, started.Message);
        await using RawClient admin = await server.AdministratorAsync(AdminPassword);
        var locked = await admin.SendAsync<CustomerResult<CustomerSummary>>(NetworkMessageTypes.AdminCustomerUpdate, new UpdateCustomerRequest(id, "khach-khoa@test.vn", null, false));
        Check(locked.IsSuccess, locked.Message);

        // Already stored when the administrator gets the reply.
        UsageSession stored = await world.SessionAsync(started.Value!.SessionId);
        Check(stored.EndedAtUtc is not null && stored.EndReason == "KhoaTaiKhoan", $"Session not ended correctly: {stored.EndReason}");
        Check(await customer.ErrorAsync(NetworkMessageTypes.ProductList, new { }) == "PURCHASE_AUTH_REQUIRED", "The locked customer can still work.");
        RemoteCommandPollResponse poll = await customer.PollAsync();
        Check(poll.SessionStatus is { SessionEnded: true } && poll.SessionStatus.Message.Contains("khóa", StringComparison.Ordinal), "The poll must carry the reason.");
        MachineHeartbeatAck beat = await customer.HeartbeatAsync();
        Check(beat.BalanceStatus is { SessionEnded: true }, "The heartbeat must carry the reason for older clients.");
        Check((await customer.HeartbeatAsync()).BalanceStatus is null && (await customer.PollAsync()).SessionStatus is null, "The reason must be told once.");
        Check(!(await customer.LoginAsync("khach-khoa", CustomerPassword)).IsSuccess, "A locked account logged in.");
        Check((await customer.LoginAsync("khach-cu", CustomerPassword)).IsSuccess && (await customer.StartSessionAsync()).IsSuccess, "The machine must serve the next customer.");
        var log = await admin.SendAsync<List<AdministrativeAuditSummary>>(NetworkMessageTypes.AdminAuditList, new { });
        Check(log.Any(row => row.Action == NetworkMessageTypes.AdminCustomerUpdate && row.SourceMachine == "QUAY-CU" && row.Description.Contains("khóa tài khoản", StringComparison.Ordinal) && row.Description.Contains("kết thúc phiên", StringComparison.Ordinal)), "Lock not in the log.");
    });

    await Run("A new password ends the session everywhere; the old password and old login are dead", async () =>
    {
        await using var server = await TestServer.StartAsync(world);
        await world.AddCustomerAsync("khach-mk", CustomerPassword, 50_000m);
        await using RawClient playing = await server.ConnectMachineAsync("MAY-CU");
        Check((await playing.LoginAsync("khach-mk", CustomerPassword)).IsSuccess, "Login failed.");
        SessionResult<UsageSessionSummary> started = await playing.StartSessionAsync();
        Check(started.IsSuccess, started.Message);
        await using RawClient other = await server.ConnectAsync();
        Check((await other.SendAsync<PasswordResetResponse>(NetworkMessageTypes.AuthForgotPassword, new RequestPasswordResetRequest("khach-mk", UserRole.Client))).IsSuccess, "Reset not started.");
        string otp = await server.WaitForOtpAsync("khach-mk@test.vn");
        const string newPassword = "MatKhauMoi!2026";
        Check((await other.SendAsync<PasswordResetResponse>(NetworkMessageTypes.AuthResetPassword, new CompletePasswordResetRequest("khach-mk", UserRole.Client, otp, newPassword))).IsSuccess, "Reset failed.");
        Check((await world.SessionAsync(started.Value!.SessionId)).EndReason == "DoiMatKhau", "Session not ended by the new password.");
        Check((await playing.PollAsync()).SessionStatus?.Message.Contains("Mật khẩu", StringComparison.Ordinal) == true, "The player was not told.");
        Check(await playing.ErrorAsync(NetworkMessageTypes.SessionGetActive, new { }) == "SESSION_AUTHENTICATION_REQUIRED", "The old login still works.");
        Check(!(await playing.LoginAsync("khach-mk", CustomerPassword)).IsSuccess, "The old password still works.");
        Check((await playing.LoginAsync("khach-mk", newPassword)).IsSuccess, "The new password does not work.");
        Check((await playing.PollAsync()).SessionStatus is null, "A stale reason would throw out the new login.");
    });

    await Run("A login that overlaps a revocation gets no token", () =>
    {
        var sessions = new SessionManager();
        var account = new UserAccount { Id = Guid.NewGuid(), Username = "u", Role = UserRole.Client, PasswordHash = new("x", 1, "", ""), IsActive = true };
        long mark = sessions.RevocationMark;
        sessions.RevokeAllForUser(Guid.NewGuid());
        Check(sessions.TryCreate(account, DateTimeOffset.UtcNow, mark) is not null, "Another account's revocation must not matter.");
        sessions.RevokeAllForUser(account.Id);
        Check(sessions.TryCreate(account, DateTimeOffset.UtcNow, mark) is null, "The old check of the account was accepted.");
        Check(sessions.TryCreate(account, DateTimeOffset.UtcNow, sessions.RevocationMark) is not null, "A later login must work.");
        return Task.CompletedTask;
    });

    // ------------------------------------------------------------------ connection limits
    await Run("Connections: limit per address, slots are given back, other addresses are not affected", async () =>
    {
        await using var server = await TestServer.StartAsync(world, new ConnectionLimits { MaxConnectionsPerIp = 3, MaxConnections = 5 });
        var held = new List<RawClient>();
        for (int i = 0; i < 3; i++) { held.Add(await server.ConnectAsync("127.0.0.41")); await held[i].StatusAsync(); }
        await using (RawClient fourth = await server.ConnectAsync("127.0.0.41")) Check(await fourth.IsClosedWithinAsync(3), "The fourth connection of one address was accepted.");
        for (int i = 0; i < 2; i++) { held.Add(await server.ConnectAsync("127.0.0.42")); await held[^1].StatusAsync(); }
        await using (RawClient sixth = await server.ConnectAsync("127.0.0.43")) Check(await sixth.IsClosedWithinAsync(3), "The total limit was exceeded.");
        foreach (RawClient client in held) await client.DisposeAsync();
        await Task.Delay(500);
        await using RawClient again = await server.ConnectAsync("127.0.0.41");
        await again.StatusAsync();
    });

    await Run("Connections: a silent or endless unproved one is closed, a proved machine is kept", async () =>
    {
        var limits = new ConnectionLimits { UnverifiedIdle = TimeSpan.FromSeconds(2), UnverifiedTotal = TimeSpan.FromSeconds(5) };
        await using var server = await TestServer.StartAsync(world, limits);
        await using RawClient machine = await server.ConnectMachineAsync("MAY-CU");
        await using RawClient silent = await server.ConnectAsync();
        await using RawClient talker = await server.ConnectAsync();
        var elapsed = Stopwatch.StartNew();
        Task<bool> silentClosed = silent.IsClosedWithinAsync(4.5);
        double? talkerClosedAt = null;
        while (elapsed.Elapsed < TimeSpan.FromSeconds(9) && talkerClosedAt is null)
        {
            await Task.Delay(500);
            try { await talker.StatusAsync(); } catch (Exception) { talkerClosedAt = elapsed.Elapsed.TotalSeconds; }
        }
        Check(await silentClosed, "The silent connection stayed open.");
        Check(talkerClosedAt is > 4 and < 9, $"The endless connection was closed at {talkerClosedAt} s.");
        Check((await machine.HeartbeatAsync()).ComputerId > 0, "A proved machine was closed.");
    });

    await Run("Requests: a stranger who uses up the name of a machine blocks only himself", async () =>
    {
        await using var server = await TestServer.StartAsync(world);
        await using RawClient flood = await server.ConnectAsync("127.0.0.51");
        string? last = null;
        for (int i = 0; i < 41; i++) last = await flood.ErrorAsync(NetworkMessageTypes.MachineHandshakeBegin, new MachineHandshakeBeginRequest("MAY-CU"));
        Check(last == "RATE_LIMITED", $"Expected RATE_LIMITED, got {last}.");
        await using RawClient owner = await server.ConnectMachineAsync("MAY-CU", "127.0.0.52");
        Check(owner.Machine is not null, "The real machine was blocked.");
        await using RawClient mail = await server.ConnectAsync("127.0.0.53");
        string? error = null;
        for (int i = 0; i < 11; i++) error = await mail.ErrorAsync(NetworkMessageTypes.AuthForgotPassword, new RequestPasswordResetRequest("khong-co-" + i, UserRole.Client));
        Check(error == "RATE_LIMITED", "Password mails per address are not limited.");
    });

    // ------------------------------------------------------------------ long-running machine
    await Run("A machine that stays on for more than eight hours keeps its proof; a silent one loses it", async () =>
    {
        var clock = new ManualClock();
        await using var server = await TestServer.StartAsync(world, clock: clock);
        await using RawClient on = await server.ConnectMachineAsync("MAY-CU");
        for (int hour = 0; hour < 10; hour++) { clock.Advance(TimeSpan.FromHours(1)); await on.HeartbeatAsync(); }
        Check((await on.LoginAsync("khach-cu", CustomerPassword)).IsSuccess && (await on.StartSessionAsync()).IsSuccess, "No session after ten hours.");
        await world.AddMachineAsync("MAY-10-GIO", "Client");
        await using RawClient silent = await server.ConnectMachineAsync("MAY-10-GIO");
        clock.Advance(TimeSpan.FromHours(8.1));
        Check(await silent.ErrorAsync(NetworkMessageTypes.AuthLogin, new LoginRequest("khach-cu", CustomerPassword)) == "AUTH_MACHINE_REQUIRED", "An expired proof was accepted.");
    });

    // ------------------------------------------------------------------ TLS
    await Run("TLS: Strict13 refuses TLS 1.2, Compatible accepts both, a stuck handshake is closed", async () =>
    {
        await using (var strict = await TestServer.StartAsync(world, new ConnectionLimits { TlsHandshake = TimeSpan.FromSeconds(2) }, tls: TlsPolicy.Parse("strict13")))
        {
            await using RawClient modern = await strict.ConnectAsync(tls: SslProtocols.Tls13);
            await modern.StatusAsync();
            bool refused = false;
            try { await using RawClient old = await strict.ConnectAsync(tls: SslProtocols.Tls12); await old.StatusAsync(); }
            catch (Exception) { refused = true; }
            Check(refused, "Strict13 accepted TLS 1.2.");
            await using RawClient stuck = await strict.ConnectAsync(tls: SslProtocols.None);
            Check(await stuck.IsClosedWithinAsync(6), "A connection stuck before TLS stayed open.");
        }

        await using var compatible = await TestServer.StartAsync(world, tls: TlsPolicy.Parse(null));
        foreach (SslProtocols protocol in new[] { SslProtocols.Tls12, SslProtocols.Tls13 })
        {
            await using RawClient client = await compatible.ConnectAsync(tls: protocol);
            await client.StatusAsync();
        }

        string log = serverLog.ToString();
        Check(log.Contains("TLS Tls13, cipher TLS_", StringComparison.Ordinal) && log.Contains("TLS Tls12, cipher TLS_", StringComparison.Ordinal), "Protocol and cipher are not in the log.");
        Check(log.Contains("TLS khong thanh cong", StringComparison.Ordinal), "The refused handshake is not in the log.");
        try { TlsPolicy.Parse("Tls10"); Check(false, "Unknown profile accepted."); } catch (InvalidOperationException ex) when (ex.Message.Contains("NETCAFE_TLS_PROFILE", StringComparison.Ordinal)) { }
    });

    await Run("Answers: a full log is longer than a request and must not cost the administrator the connection", async () =>
    {
        await world.FillAuditLogAsync("quantri", 400);
        await using var server = await TestServer.StartAsync(world);
        await using RawClient admin = await server.AdministratorAsync(AdminPassword);
        NetworkMessage reply = await admin.ExchangeAsync(NetworkMessageTypes.AdminAuditList, new { });
        int size = reply.Data.GetRawText().Length;
        Check(reply.Data.GetArrayLength() == 300 && size > FrameProtocol.MaxPayloadSize, $"Unexpected answer: {size} bytes");
        Check(size < FrameProtocol.MaxResponseSize / 2, "The longest possible log must fit easily.");
        Check((await admin.HeartbeatAsync()).ComputerId > 0, "The connection must live on.");
        // The scenarios that follow look for their own entries among the newest ones.
        await world.ExecuteAsync("DELETE dbo.NHAT_KY_QUAN_TRI WHERE HanhDong = 'TEST'");
    });

    // ------------------------------------------------------------------ protocol, two-factor login
    part = "second-factor";
    await new SecondFactorScenarios(world, Check).RunAsync(Run);

    // ------------------------------------------------------------------ backups, health, alerts
    part = "operations";
    await new OperationsScenarios(world, AdminPassword, Check).RunAsync(Run);

    // ------------------------------------------------------------------ client updates
    part = "update";
    await new UpdateScenarios(world, AdminPassword, Check).RunAsync(Run);

    // ------------------------------------------------------------------ log file
    part = "log";
    await new LogScenarios(world, AdminPassword, CustomerPassword, Check).RunAsync(Run);
    part = "all";

    await Run("The server log holds no password, code, token or machine key", async () =>
    {
        await logFile.DisposeAsync();
        string file = string.Concat(Directory.GetFiles(logFolder).Select(File.ReadAllText));
        string log = serverLog.ToString();
        // The scenarios of the part "log" write to files of their own.
        Check(log.Length > 1000 && (file.Length > 1000 || only == "log"), "The log was not captured.");
        foreach (string secret in world.Secrets.Concat([AdminPassword, CustomerPassword, "MatKhauMoi!2026", "SaiMatKhau!"]))
            Check(!log.Contains(secret, StringComparison.Ordinal) && !file.Contains(secret, StringComparison.Ordinal), "A secret is in the server log.");
        // A name written twice makes a line that ConvertFrom-Json of Show-ServerLog.ps1 refuses.
        foreach (string line in file.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using JsonDocument entry = JsonDocument.Parse(line);
            string[] names = [.. entry.RootElement.EnumerateObject().Select(field => field.Name)];
            Check(names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length, "A field is twice in: " + line);
        }
        foreach (string person in new[] { "khach-cu", "quantri", "@test.vn", new SqlConnectionStringBuilder(connection).DataSource })
            Check(!file.Contains(person, StringComparison.OrdinalIgnoreCase), "The log file names " + person);
    });
}
finally
{
    await TestServer.DropDatabaseAsync(connection);
    await logFile.DisposeAsync();
    Directory.Delete(logFolder, recursive: true);
}

screen.WriteLine($"{passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
