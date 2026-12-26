using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Security;
using NetCafeManager.Shared.Sessions;

var cases = new List<(string Name, Func<Task> Run)>();
void Add(string name, Func<Task> run) => cases.Add((name, run));
void Check(bool value, string message = "Assertion failed")
{
    if (!value) throw new InvalidOperationException(message);
}
async Task Throws<T>(Func<Task> run) where T : Exception
{
    try { await run(); } catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
NetworkMessage Request(string type, object payload, string? machine = "SPOOFED") =>
    new(Guid.NewGuid().ToString("N"), type, machine, null,
        JsonSerializer.SerializeToElement(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
T Result<T>(NetworkMessage? message) => message!.Data.Deserialize<T>(
    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
string? LegacyError(NetworkMessage? message) => message!.Data.GetProperty("code").GetString();
TcpConnectionContext Context(TimeProvider clock)
{
    var context = new TcpConnectionContext();
    DateTimeOffset now = clock.GetUtcNow();
    context.SetVerifiedMachine(new VerifiedMachine(7, "PC-07", now, now.AddHours(1)), now);
    return context;
}

Add("five failed passwords block a correct password until lockout expires", async () =>
{
    var f = new LoginFixture();
    for (int i = 0; i < 5; i++) Check(!(await f.Login(false)).IsSuccess);
    LoginResponse denied = await f.Login(true);
    Check(!denied.IsSuccess && denied.ErrorCode == "AUTH_INVALID_CREDENTIALS");
    Check(f.Hasher.Verifications == 5, "Locked requests must not invoke the hasher");
    f.Clock.Advance(TimeSpan.FromMinutes(5));
    Check((await f.Login(true)).IsSuccess);
});
Add("database aliases and casing share the canonical account ID budget", async () =>
{
    var f = new LoginFixture();
    for (int i = 0; i < 5; i++)
        Check(!(await f.Service.LoginAsync(new LoginRequest(i % 2 == 0 ? "cafe" : "CAFÉ", "Wrong!123"))).IsSuccess);
    Check(!(await f.Service.LoginAsync(new LoginRequest("another-db-alias", "Correct!123"))).IsSuccess);
    Check(f.Hasher.Verifications == 5);
});
Add("successful login clears the failure budget", async () =>
{
    var f = new LoginFixture();
    for (int i = 0; i < 4; i++) await f.Login(false);
    Check((await f.Login(true)).IsSuccess);
    for (int i = 0; i < 4; i++) await f.Login(false);
    Check((await f.Login(true)).IsSuccess);
});
Add("failure window expires and denied calls do not extend lockout", async () =>
{
    var f = new LoginFixture();
    for (int i = 0; i < 4; i++) await f.Login(false);
    f.Clock.Advance(TimeSpan.FromMinutes(5));
    await f.Login(false);
    Check((await f.Login(true)).IsSuccess);
    for (int i = 0; i < 5; i++) await f.Login(false);
    f.Clock.Advance(TimeSpan.FromMinutes(4));
    Check(!(await f.Login(true)).IsSuccess);
    f.Clock.Advance(TimeSpan.FromMinutes(1));
    Check((await f.Login(true)).IsSuccess);
});
Add("cancellation does not consume a failed-password attempt", async () =>
{
    var f = new LoginFixture();
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    await Throws<OperationCanceledException>(() => f.Service.LoginAsync(
        new LoginRequest("client", "Correct!123"), cancellation.Token));
    Check(f.Repository.Lookups == 0);
    Check((await f.Login(true)).IsSuccess);
});
Add("invalid input is rejected before repository lookup", async () =>
{
    var f = new LoginFixture();
    foreach (LoginRequest request in new[] { new LoginRequest(new string('x', 51), "Correct!123"),
        new LoginRequest("client", "short"), new LoginRequest("client", new string('x', 65)) })
        Check(!(await f.Service.LoginAsync(request)).IsSuccess);
    Check(f.Repository.Lookups == 0 && f.Hasher.Verifications == 0);
});
Add("unknown and inactive accounts do not receive sessions", async () =>
{
    var f = new LoginFixture();
    f.Repository.ReturnMissing = true;
    LoginResponse missing = await f.Login(true);
    f.Repository.ReturnMissing = false;
    f.Repository.Account.IsActive = false;
    LoginResponse inactive = await f.Login(true);
    Check(!missing.IsSuccess && !inactive.IsSuccess && missing.ErrorCode == inactive.ErrorCode);
    Check(missing.SessionToken is null && inactive.SessionToken is null);
});
Add("verifier exception releases an in-flight reservation", async () =>
{
    var f = new LoginFixture();
    f.Hasher.Fail = true;
    await Throws<InvalidOperationException>(() => f.Login(true));
    f.Hasher.Fail = false;
    Check((await f.Login(true)).IsSuccess);
});
Add("parallel attempts cannot reserve the same identity twice", async () =>
{
    var limiter = new LoginAttemptLimiter();
    using LoginAttemptLimiter.Attempt first = limiter.TryBegin("account:shared")!;
    LoginAttemptLimiter.Attempt?[] others = await Task.WhenAll(Enumerable.Range(0, 32)
        .Select(_ => Task.Run(() => limiter.TryBegin("ACCOUNT:SHARED"))));
    Check(others.All(value => value is null));
    first.RecordFailure();
    first.RecordFailure();
    using LoginAttemptLimiter.Attempt next = limiter.TryBegin("account:shared")!;
    Check(next is not null);
});
Add("bounded limiter fails closed and cleans expired idle entries", () =>
{
    var clock = new ManualClock();
    var limiter = new LoginAttemptLimiter(clock, maximumTrackedIdentities: 2);
    using var one = limiter.TryBegin("one");
    using var two = limiter.TryBegin("two");
    Check(limiter.TryBegin("three") is null);
    clock.Advance(TimeSpan.FromMinutes(6));
    Check(limiter.TryBegin("three") is null, "Active reservations cannot be evicted");
    one!.Dispose(); two!.Dispose();
    clock.Advance(TimeSpan.FromMinutes(1));
    using var three = limiter.TryBegin("three");
    Check(three is not null);
    return Task.CompletedTask;
});
Add("heartbeat boundaries distinguish waiting from disconnection", () =>
{
    DateTimeOffset start = DateTimeOffset.UtcNow;
    Check(HeartbeatDefaults.Interval == TimeSpan.FromSeconds(30));
    Check(HeartbeatDefaults.Timeout == TimeSpan.FromSeconds(60));
    Check(HeartbeatDefaults.EffectiveTimeout == TimeSpan.FromSeconds(65));
    Check(HeartbeatTimeoutPolicy.GetHealth(null, start) == HeartbeatConnectionHealth.Unknown);
    Check(HeartbeatTimeoutPolicy.GetHealth(start, start.AddSeconds(45)) == HeartbeatConnectionHealth.Healthy);
    Check(HeartbeatTimeoutPolicy.GetHealth(start, start.AddSeconds(45).AddTicks(1)) == HeartbeatConnectionHealth.AwaitingHeartbeat);
    Check(HeartbeatTimeoutPolicy.GetHealth(start, start.AddSeconds(60)) == HeartbeatConnectionHealth.AwaitingHeartbeat);
    Check(HeartbeatTimeoutPolicy.GetHealth(start, start.AddSeconds(65)) == HeartbeatConnectionHealth.AwaitingHeartbeat);
    Check(HeartbeatTimeoutPolicy.GetHealth(start, start.AddSeconds(65).AddTicks(1)) == HeartbeatConnectionHealth.Disconnected);
    Check(HeartbeatTimeoutPolicy.GetHealth(start.AddSeconds(65), start.AddSeconds(65)) == HeartbeatConnectionHealth.Healthy);
    return Task.CompletedTask;
});

const string unusedConnection = "Server=(localdb)\\MSSQLLocalDB;Database=Unused;Integrated Security=True;TrustServerCertificate=True";
MachineTcpHandler PollHandler(ManualClock clock, TestDispatcher dispatcher) => new(
    new MachineHandshakeService(unusedConnection, new DictionaryMachineKeyProvider(new Dictionary<string, byte[]>()), clock),
    new MachineHeartbeatService(unusedConnection, clock), remoteCommands: dispatcher, timeProvider: clock);
Add("command polling rejects unverified machines before any database work", async () =>
{
    var clock = new ManualClock(); var dispatcher = new TestDispatcher();
    NetworkMessage? response = await PollHandler(clock, dispatcher).HandleAsync(
        Request(NetworkMessageTypes.MachineRemoteCommandPoll, new RemoteCommandPollRequest(clock.GetUtcNow())),
        new TcpConnectionContext(), null);
    Check(LegacyError(response) == "COMMAND_MACHINE_REQUIRED" && dispatcher.Polls == 0);
    Check(response!.ErrorCode == "MACHINE_NOT_VERIFIED");
});
Add("expired or timed-out machine cannot poll commands", async () =>
{
    var clock = new ManualClock(); var dispatcher = new TestDispatcher();
    var handler = PollHandler(clock, dispatcher);
    var context = Context(clock); context.HeartbeatTimedOut = true;
    var request = Request(NetworkMessageTypes.MachineRemoteCommandPoll, new RemoteCommandPollRequest(clock.GetUtcNow()));
    Check(LegacyError(await handler.HandleAsync(request, context, null)) == "COMMAND_VERIFICATION_EXPIRED");
    context.HeartbeatTimedOut = false; clock.Advance(TimeSpan.FromHours(1));
    Check(LegacyError(await handler.HandleAsync(request, context, null)) == "COMMAND_VERIFICATION_EXPIRED");
    Check(dispatcher.Polls == 0);
});
Add("polling binds machine identity to handshake and never renews heartbeat", async () =>
{
    var clock = new ManualClock(); var dispatcher = new TestDispatcher();
    var context = Context(clock); DateTimeOffset? heartbeat = context.LastHeartbeatReceivedAt;
    clock.Advance(TimeSpan.FromSeconds(20));
    NetworkMessage? response = await PollHandler(clock, dispatcher).HandleAsync(
        Request(NetworkMessageTypes.MachineRemoteCommandPoll,
            new RemoteCommandPollRequest(clock.GetUtcNow().AddYears(5)), "PC-999"), context, null);
    var result = Result<SessionResult<RemoteCommandPollResponse>>(response);
    Check(result.IsSuccess && result.Value?.PendingCommand?.CommandId == dispatcher.Command.CommandId);
    Check(dispatcher.Machine?.ComputerId == 7 && context.LastHeartbeatReceivedAt == heartbeat);
});
Add("invalid poll payload and cancellation do not reach dispatcher", async () =>
{
    var clock = new ManualClock(); var dispatcher = new TestDispatcher();
    var handler = PollHandler(clock, dispatcher); var context = Context(clock);
    NetworkMessage invalid = Request(NetworkMessageTypes.MachineRemoteCommandPoll, "not-an-object");
    Check(LegacyError(await handler.HandleAsync(invalid, context, null)) == "MACHINE_INVALID_REQUEST");
    using var cancel = new CancellationTokenSource(); cancel.Cancel();
    await Throws<OperationCanceledException>(() => handler.HandleAsync(
        Request(NetworkMessageTypes.MachineRemoteCommandPoll, new RemoteCommandPollRequest(clock.GetUtcNow())),
        context, null, cancel.Token));
    Check(dispatcher.Polls == 0);
});
Add("expired and timed-out connections cannot acknowledge remote commands", async () =>
{
    var clock = new ManualClock(); var dispatcher = new TestDispatcher();
    var handler = PollHandler(clock, dispatcher); var context = Context(clock);
    NetworkMessage request = Request(NetworkMessageTypes.MachineRemoteCommandResult,
        new RemoteCommandResultRequest(Guid.NewGuid(), true, null));
    context.HeartbeatTimedOut = true;
    Check(LegacyError(await handler.HandleAsync(request, context, null)) == "COMMAND_VERIFICATION_EXPIRED");
    context.HeartbeatTimedOut = false; clock.Advance(TimeSpan.FromHours(1));
    Check(LegacyError(await handler.HandleAsync(request, context, null)) == "COMMAND_VERIFICATION_EXPIRED");
});
Add("registration TCP rejects unverified, expired and logged-in contexts", async () =>
{
    var f = new Fixture(); var handler = new RegistrationTcpHandler(f.Service, f.Clock);
    var request = Request(RegistrationMessageTypes.RequestOtp, f.Profile());
    Check(LegacyError(await handler.HandleAsync(request, new TcpConnectionContext())) == "REGISTRATION_MACHINE_REQUIRED");
    var context = Context(f.Clock); context.SessionToken = "active-session";
    Check(LegacyError(await handler.HandleAsync(request, context)) == "REGISTRATION_SESSION_ACTIVE");
    context.SessionToken = null; f.Clock.Advance(TimeSpan.FromHours(1));
    Check(LegacyError(await handler.HandleAsync(request, context)) == "REGISTRATION_MACHINE_REQUIRED");
    Check(f.Sender.Sent.Count == 0);
});
Add("registration TCP rejects role/balance injection and malformed payloads", async () =>
{
    var f = new Fixture(); var handler = new RegistrationTcpHandler(f.Service, f.Clock);
    var context = Context(f.Clock);
    foreach (NetworkMessage request in new[] {
        Request(RegistrationMessageTypes.RequestOtp, new { fullName = "Client", username = "client", email = "c@example.test", role = "Administrator" }),
        Request(RegistrationMessageTypes.Complete, new { registrationId = Guid.NewGuid(), verificationToken = new string('A', 64), password = "Password!123", confirmPassword = "Password!123", balance = 100000 }),
        Request(RegistrationMessageTypes.VerifyOtp, new { registrationId = "invalid-guid", otp = "123456" }),
        Request(RegistrationMessageTypes.RequestOtp, "not-an-object") })
        Check(LegacyError(await handler.HandleAsync(request, context)) == "REGISTRATION_INVALID_REQUEST");
    Check(f.Sender.Sent.Count == 0 && f.Repository.Accounts.Count == 0);
});
Add("registration TCP preserves routing and cancellation", async () =>
{
    var f = new Fixture(); var handler = new RegistrationTcpHandler(f.Service, f.Clock);
    Check(await handler.HandleAsync(Request("UNRELATED", new { }), new TcpConnectionContext()) is null);
    using var cancel = new CancellationTokenSource(); cancel.Cancel();
    await Throws<OperationCanceledException>(() => handler.HandleAsync(
        Request(RegistrationMessageTypes.RequestOtp, f.Profile()), Context(f.Clock), cancel.Token));
    Check(f.Sender.Sent.Count == 0);
});
Add("registration source budget survives new connections and rotated identities", async () =>
{
    var f = new Fixture(); var handler = new RegistrationTcpHandler(f.Service, f.Clock);
    for (int i = 0; i < 3; i++)
        Check(Result<RegistrationResponse>(await handler.HandleAsync(
            Request(RegistrationMessageTypes.RequestOtp, f.Profile("source" + i)), Context(f.Clock))).IsSuccess);
    NetworkMessage? denied = await handler.HandleAsync(
        Request(RegistrationMessageTypes.RequestOtp, f.Profile("source4")), Context(f.Clock));
    Check(LegacyError(denied) == "REGISTRATION_RATE_LIMITED" && f.Sender.Sent.Count == 3);
    f.Clock.Advance(TimeSpan.FromMinutes(1));
    Check(Result<RegistrationResponse>(await handler.HandleAsync(
        Request(RegistrationMessageTypes.RequestOtp, f.Profile("source5")), Context(f.Clock))).IsSuccess);
    Check(f.Sender.Sent.Count == 4);
});
Add("registration rate limits count parallel requests and isolate machine budgets", async () =>
{
    var clock = new ManualClock(); var limiter = new NetCafeManager.Server.Authentication.Registration.RegistrationSourceRateLimiter(clock);
    bool[] results = await Task.WhenAll(Enumerable.Range(0, 60).Select(_ =>
        Task.Run(() => limiter.TryAcquire(7, requestsEmail: false))));
    Check(results.Count(allowed => allowed) == 30);
    Check(limiter.TryAcquire(8, requestsEmail: true));
    Check(!limiter.TryAcquire(0, requestsEmail: false));
});
Add("real TCP frames route complete registration with test-only SQL/email adapters", async () =>
{
    var f = new Fixture();
    var server = new TcpServer(IPAddress.Loopback, 0, timeProvider: f.Clock,
        connectionContextFactory: () => Context(f.Clock),
        registrationHandler: new RegistrationTcpHandler(f.Service, f.Clock));
    using var cancellation = new CancellationTokenSource();
    Task running = server.StartAsync(cancellation.Token);
    using var client = new TcpClient();
    try
    {
        await client.ConnectAsync(server.BoundEndpoint!.Address, server.BoundEndpoint.Port);
        using NetworkStream stream = client.GetStream();
        async Task<RegistrationResponse> Send(string type, object payload)
        {
            NetworkMessage response = await Exchange(Request(type, payload, "PC-07"));
            return Result<RegistrationResponse>(response);
        }
        async Task<NetworkMessage> Exchange(NetworkMessage request)
        {
            await FrameProtocol.SendAsync(stream, request);
            NetworkMessage response = await FrameProtocol.ReceiveAsync(stream).WaitAsync(TimeSpan.FromSeconds(10))
                ?? throw new InvalidOperationException("Missing TCP response");
            Check(response.ReplyTo == request.Id);
            return response;
        }
        // The server itself refuses a message that names another machine; handlers never see it.
        Check(LegacyError(await Exchange(Request(RegistrationMessageTypes.RequestOtp, f.Profile()))) == "MACHINE_ID_MISMATCH");
        Check(f.Sender.Sent.Count == 0);
        RegistrationResponse issued = await Send(RegistrationMessageTypes.RequestOtp, f.Profile());
        RegistrationResponse verified = await Send(RegistrationMessageTypes.VerifyOtp,
            new VerifyRegistrationOtpRequest(issued.RegistrationId!.Value, f.Sender.Sent.Single().Otp));
        RegistrationResponse completed = await Send(RegistrationMessageTypes.Complete, f.Completion(verified));
        Check(completed.IsSuccess && f.Repository.Accounts.Single().Role == UserRole.Client);
        Check(f.Repository.Accounts.Single().Balance == 0m);
        Check(!(await Send(RegistrationMessageTypes.Complete, f.Completion(verified))).IsSuccess);
        Check(f.Repository.Accounts.Count == 1);
    }
    finally
    {
        client.Dispose(); cancellation.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }
});

int failures = 0;
foreach (var test in cases)
{
    try { await test.Run(); Console.WriteLine("PASS " + test.Name); }
    catch (Exception error) { failures++; Console.WriteLine("FAIL " + test.Name + ": " + error.GetType().Name + ": " + error.Message); }
}
Console.WriteLine($"Hiep Server: {cases.Count - failures}/{cases.Count} passed");
return failures == 0 ? 0 : 1;

internal sealed class LoginFixture
{
    internal ManualClock Clock { get; } = new();
    internal AliasRepository Repository { get; } = new();
    internal LoginHasher Hasher { get; } = new();
    internal AuthenticationService Service { get; }
    internal LoginFixture() => Service = new(Repository, Hasher, new SessionManager(), Clock);
    internal Task<LoginResponse> Login(bool correct) => Service.LoginAsync(
        new LoginRequest("client", correct ? "Correct!123" : "Wrong!123"));
}
internal sealed class LoginHasher : IPasswordHasher
{
    internal int Verifications;
    internal bool Fail;
    public PasswordHash HashPassword(string password) => throw new NotSupportedException();
    public bool NeedsRehash(PasswordHash hash) => false;
    public bool VerifyPassword(string password, PasswordHash hash)
    {
        Interlocked.Increment(ref Verifications);
        if (Fail) throw new InvalidOperationException("Simulated verifier failure");
        return password == "Correct!123";
    }
}
internal sealed class AliasRepository : IUserAccountRepository
{
    internal int Lookups;
    internal bool ReturnMissing;
    internal UserAccount Account { get; } = new()
    {
        Id = Guid.NewGuid(), Username = "client", Role = UserRole.Client,
        PasswordHash = new PasswordHash("test-only", 1, "", "")
    };
    public Task<UserAccount?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref Lookups);
        return Task.FromResult(ReturnMissing ? null : Account);
    }
    public Task<bool> TryUpgradePasswordHashAsync(Guid id, string oldHash, PasswordHash hash,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
internal sealed class TestDispatcher : IRemoteCommandDispatcher
{
    internal int Polls;
    internal VerifiedMachine? Machine;
    internal PendingRemoteCommand Command { get; } = new(Guid.NewGuid(), RemoteCommandTypes.LockComputer, null);
    public Task<SessionResult<RemoteCommandPollResponse>> PollAsync(VerifiedMachine machine, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Polls++; Machine = machine;
        return Task.FromResult(SessionResult<RemoteCommandPollResponse>.Success(
            new(Command, ComputerStatuses.Available), "Test command"));
    }
    public Task<PendingRemoteCommand?> TakePendingAsync(VerifiedMachine machine, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<SessionResult<RemoteCommandSummary>> CompleteAsync(VerifiedMachine machine, RemoteCommandResultRequest request,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
