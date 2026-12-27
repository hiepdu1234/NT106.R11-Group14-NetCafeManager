using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Authentication.TwoFactor;
using NetCafeManager.Shared.Sessions;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Monitoring;
using NetCafeManager.Shared.Networking;

/// <summary>Protocol version, two-factor login of administrators and asking again (P1).</summary>
internal sealed class SecondFactorScenarios(World world, Action<bool, string> check)
{
    private const string Password = "QuanTriHaiLop!2026";
    private const string Machine = "QUAY-HAI-LOP";

    internal async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("Codes: the published examples of RFC 6238 and RFC 4648, one step of clock error", Standards);
        await run("Secrets: sealed for one account and one server only", Sealing);
        await run("Protocol: a greeting agrees on a version, every other version is refused", Protocol);
        await run("Protocol: the machine list shows which program a connected machine runs", ProgramVersions);
        await world.AddMachineAsync(Machine, MachineDeviceTypes.Administration);
        await run("Asking again: dangerous requests only, five minutes, this connection only", AskingAgain);
        await run("Two-factor: turned on with a code, nothing readable is stored", TurningOn);
        await run("Two-factor: the password alone opens nothing, a code works once", LoggingIn);
        await run("Two-factor: a recovery code works once, a new set replaces the old one", RecoveryCodes);
        await run("Two-factor: wrong codes are limited and the right password does not reset them", Guessing);
        await run("Two-factor: the second step ends after five minutes or when access is taken away", Interrupted);
        await run("Two-factor: an old client is told to update instead of getting in", OldClient);
        await run("Two-factor: turned off with a code only, then the password is enough", TurningOff);
    }

    private Task Standards()
    {
        byte[] secret = Encoding.ASCII.GetBytes("12345678901234567890");
        foreach (var (time, code) in new[]
                 {
                     (59L, "94287082"), (1111111109L, "07081804"), (1111111111L, "14050471"),
                     (1234567890L, "89005924"), (2000000000L, "69279037"), (20000000000L, "65353130")
                 })
        {
            string actual = Totp.Compute(secret, Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(time)), 8);
            check(actual == code, $"At {time}: {actual}, expected {code}");
        }

        foreach (var (plain, text) in new[] { ("", ""), ("f", "MY"), ("fo", "MZXQ"), ("foo", "MZXW6"), ("foob", "MZXW6YQ"), ("fooba", "MZXW6YTB"), ("foobar", "MZXW6YTBOI") })
        {
            check(Base32.Encode(Encoding.ASCII.GetBytes(plain)) == text, $"Base32 of '{plain}'");
            check(Encoding.ASCII.GetString(Base32.Decode(text)) == plain, $"Base32 back to '{plain}'");
        }

        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1111111109);
        long step = Totp.StepAt(now);
        for (int drift = -3; drift <= 3; drift++)
            check(Totp.FindStep(secret, Totp.Compute(secret, step + drift), now) == (Math.Abs(drift) <= 1 ? step + drift : null), $"Clock error of {drift} steps");
        foreach (string wrong in new[] { "", "12345", "1234567", "abcdef", "１２３４５６" })
            check(Totp.FindStep(secret, wrong, now) is null, $"'{wrong}' was accepted.");
        return Task.CompletedTask;
    }

    private Task Sealing()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(Totp.SecretLength);
        Guid account = Guid.NewGuid();
        var protector = new TwoFactorProtector(world.Master);
        string text = protector.Seal(account, secret);
        check(text.Length <= 256 && protector.Open(account, text)!.SequenceEqual(secret), "The own secret must open.");
        check(protector.Seal(account, secret) != text, "Sealing twice must not look the same.");
        check(protector.Open(Guid.NewGuid(), text) is null, "Copied to another account it must not open.");
        check(new TwoFactorProtector(RandomNumberGenerator.GetBytes(32)).Open(account, text) is null, "With another master secret it must not open.");
        check(protector.Open(account, "???") is null && protector.Open(account, text[..^8] + "AAAAAAA=") is null, "A damaged value must not open.");
        check(protector.HashRecoveryCode(account, "A") != protector.HashRecoveryCode(Guid.NewGuid(), "A"), "Recovery codes must be bound to the account.");
        return Task.CompletedTask;
    }

    private async Task Protocol()
    {
        await using var server = await TestServer.StartAsync(world);
        async Task<ProtocolHelloResponse> Greet(int minimum, int maximum)
        {
            await using RawClient fresh = await server.ConnectAsync();
            return await fresh.SendAsync<ProtocolHelloResponse>(NetworkMessageTypes.ProtocolHello, new ProtocolHelloRequest(minimum, maximum, "9.9.9", ["step-up", "fly"]));
        }

        ProtocolHelloResponse same = await Greet(1, 2);
        check(same is { IsSuccess: true, Version: 2, MinimumVersion: 1, MaximumVersion: 2 } && same.Capabilities.SequenceEqual(ProtocolCapabilities.All), "The current version must be agreed.");
        check((await Greet(1, 7)).Version == 2, "A newer client must be answered with what both know.");
        check((await Greet(1, 1)).Version == 1, "A client that knows only version 1 must be served.");
        ProtocolHelloResponse future = await Greet(3, 7);
        check(future is { IsSuccess: false, ErrorCode: "PROTOCOL_VERSION_UNSUPPORTED", Version: 0 } && future.Message.Contains("1 đến 2", StringComparison.Ordinal), "A client from the future must be refused with the reason.");

        await using RawClient client = await server.ConnectAsync();
        foreach (object bad in new object[] { new { }, new { minimumVersion = 0, maximumVersion = 2 }, new { minimumVersion = 2, maximumVersion = 1 }, new { minimumVersion = "x" }, "text" })
            check(await client.ErrorAsync(NetworkMessageTypes.ProtocolHello, bad) == "PROTOCOL_INVALID_REQUEST", "A malformed greeting was accepted.");
        async Task<string?> With(int? version)
        {
            NetworkMessage message = TestServer.Message(NetworkMessageTypes.SetupGetStatus, new { });
            return RawClient.CodeOrNull(await client.ExchangeAsync(message with { ProtocolVersion = version }));
        }

        check(await With(null) is null && await With(1) is null && await With(2) is null, "Before a greeting both known versions are fine.");
        check(await With(0) == "PROTOCOL_VERSION_UNSUPPORTED" && await With(3) == "PROTOCOL_VERSION_UNSUPPORTED", "Unknown versions must be refused without a greeting too.");
        await client.GreetAsync();
        client.Version = null;
        check(await With(2) is null, "The agreed version must work.");
        foreach (int? other in new int?[] { null, 0, 1, 3 })
            check(await With(other) == "PROTOCOL_VERSION_UNSUPPORTED", $"Version {other?.ToString() ?? "none"} after agreeing on 2");
        check(await client.ErrorAsync(NetworkMessageTypes.ProtocolHello, new ProtocolHelloRequest(1, 1, null, null)) == "PROTOCOL_ALREADY_AGREED", "The version was changed in the middle.");
        check(await With(2) is null, "The connection must live on.");
    }

    private async Task ProgramVersions()
    {
        await using var server = await TestServer.StartAsync(world);
        await using RawClient admin = await server.AdministratorAsync("QuanTri!2026");
        async Task<MachineAdminSummary> Row(string name) =>
            (await admin.SendAsync<List<MachineAdminSummary>>(NetworkMessageTypes.AdminMachineList, new { })).Single(row => row.Name == name);

        check((await Row("QUAY-CU")).ProgramVersion == "1.1.0" && (await Row("MAY-CU")).ProgramVersion is null, "Only connected machines have a version.");
        foreach (var (told, shown) in new[] { ("2.0.1-thu", "2.0.1-thu"), ("<b>1</b>", null), (new string('1', 33), null), ("", null) })
        {
            await using RawClient client = await server.ConnectAsync();
            await client.GreetAsync(told);
            await client.HandshakeAsync("MAY-CU", world.KeyOf("MAY-CU"));
            string? actual = (await Row("MAY-CU")).ProgramVersion;
            check(actual == shown, $"'{told}' is shown as '{actual}'.");
        }
    }

    private async Task AskingAgain()
    {
        await world.AddAdministratorAsync("hoi-lai", Password);
        var clock = new ManualClock();
        await using var server = await TestServer.StartAsync(world, clock: clock);
        await using RawClient admin = await LoggedInAsync(server, "hoi-lai");
        int computer = (await admin.SendAsync<List<MachineAdminSummary>>(NetworkMessageTypes.AdminMachineList, new { })).Single(row => row.Name == "MAY-CU").Id;
        Task<string?> Queue(RawClient client, object command) => client.ErrorAsync(NetworkMessageTypes.AdminRemoteCommandQueue, new { computerId = computer, commandType = command });


        foreach (string harmless in new[] { RemoteCommandTypes.LockComputer, RemoteCommandTypes.UnlockComputer, RemoteCommandTypes.LogoutComputer })
            check(await Queue(admin, harmless) is null, $"{harmless} must not ask.");
        foreach (object dangerous in new object[] { RemoteCommandTypes.ShutdownComputer, RemoteCommandTypes.RestartComputer, "tatmay", " KhoaMay", "KHOAMAY", 5, "" })
            check(await Queue(admin, dangerous) == TwoFactorErrorCodes.StepUpPassword, $"'{dangerous}' must ask for the password, a login before does not count.");
        // the last of two equal names is the one the handler reads
        using (JsonDocument twice = JsonDocument.Parse($$"""{"computerId":{{computer}},"commandType":"KhoaMay","CommandType":"TatMay"}"""))
            check(RawClient.CodeOrNull(await admin.ExchangeAsync(TestServer.Message(NetworkMessageTypes.AdminRemoteCommandQueue, new { }) with { Data = twice.RootElement.Clone() })) == TwoFactorErrorCodes.StepUpPassword, "A shutdown hidden behind a lock got through.");
        check(await Save(admin) == TwoFactorErrorCodes.StepUpPassword, "Policies must ask.");

        StepUpResponse wrong = await admin.StepUpAsync("SaiMatKhau!1");
        check(wrong is { IsSuccess: false, ErrorCode: "AUTH_INVALID_CREDENTIALS", ValidUntil: null } && await Save(admin) is not null, "A wrong password opened something.");
        StepUpResponse right = await admin.StepUpAsync(Password);
        check(right.IsSuccess && right.ValidUntil == clock.GetUtcNow().AddMinutes(5), "The right password was refused.");
        check(await Save(admin) is null && await Queue(admin, RemoteCommandTypes.ShutdownComputer) is null, "After asking again it must work.");

        await using (RawClient second = await LoggedInAsync(server, "hoi-lai"))
            check(await Save(second) == TwoFactorErrorCodes.StepUpPassword, "Another window must be asked itself.");
        clock.Advance(TimeSpan.FromMinutes(4.9));
        check(await Save(admin) is null, "Five minutes are allowed.");
        clock.Advance(TimeSpan.FromMinutes(0.2));
        check(await Save(admin) == TwoFactorErrorCodes.StepUpPassword, "After five minutes it must ask again.");
        await admin.StepUpAsync(Password);
        await admin.ExchangeAsync(NetworkMessageTypes.AuthLogout, new { });
        check(await admin.ErrorAsync(NetworkMessageTypes.AuthStepUp, new StepUpRequest(Password)) == "ADMIN_AUTHORIZATION_REQUIRED", "Nobody is logged in.");
        check((await admin.LoginAsync("hoi-lai", Password)).IsSuccess && await Save(admin) == TwoFactorErrorCodes.StepUpPassword, "The next login inherited it.");

        List<AdministrativeAuditSummary> log = await AuditAsync(admin, NetworkMessageTypes.AuthStepUp);
        check(log.Count(row => row.Succeeded) == 2 && log.Count(row => !row.Succeeded) == 1 && log.All(row => row.SourceMachine == Machine), "Asking again must be in the log.");
        for (int i = 0; i < 5; i++) await admin.StepUpAsync("SaiMatKhau!" + i);
        check((await admin.StepUpAsync(Password)).ErrorCode == "AUTH_RATE_LIMITED", "Guessing the password here must be limited.");
    }

    private readonly ManualClock _clock = new();
    private Guid _account;
    private byte[] _secret = [];
    private List<string> _recovery = [];

    // Every step counts as used after one login, so each new code needs a new half minute.
    private string NextCode()
    {
        _clock.Advance(TimeSpan.FromSeconds(Totp.PeriodSeconds));
        return Code();
    }

    private string Code(int steps = 0) => Totp.Compute(_secret, Totp.StepAt(_clock.GetUtcNow()) + steps);

    private string WrongCode() =>
        Enumerable.Range(0, 1_000_000).Select(number => number.ToString("000000"))
            .First(code => Totp.FindStep(_secret, code, _clock.GetUtcNow()) is null);

    private async Task TurningOn()
    {
        _account = await world.AddAdministratorAsync("hai-lop", Password);
        await using var server = await TestServer.StartAsync(world, clock: _clock);
        await using RawClient admin = await LoggedInAsync(server, "hai-lop");
        var status = await admin.SendAsync<TwoFactorStatus>(NetworkMessageTypes.AdminTwoFactorStatus, new { });
        check(status is { IsEnabled: false, RecoveryCodesLeft: 0 }, "It must start turned off.");
        check(await admin.ErrorAsync(NetworkMessageTypes.AdminTwoFactorBegin, new { }) == TwoFactorErrorCodes.StepUpPassword, "Turning on must ask for the password.");
        check((await Enable(admin, "123456")).ErrorCode == "TWO_FACTOR_SETUP_EXPIRED", "Nothing was begun yet.");
        check((await admin.StepUpAsync(Password)).IsSuccess, "Step-up failed.");

        TwoFactorSetup setup = (await admin.SendAsync<AdminResult<TwoFactorSetup>>(NetworkMessageTypes.AdminTwoFactorBegin, new { })).Value!;
        world.TwoFactorSecrets.Add(setup.SecretBase32);
        _secret = Base32.Decode(setup.SecretBase32);
        check(_secret.Length == 20 && setup.Uri == $"otpauth://totp/NetCafeManager:hai-lop?secret={setup.SecretBase32}&issuer=NetCafeManager", "Unexpected address for the app.");
        check((await admin.SendAsync<TwoFactorStatus>(NetworkMessageTypes.AdminTwoFactorStatus, new { })).IsEnabled is false, "Showing the QR code must not turn it on.");
        check((await Enable(admin, WrongCode())).ErrorCode == TwoFactorErrorCodes.CodeInvalid, "A wrong code turned it on.");
        string code = Code();
        AdminResult<TwoFactorRecoveryCodes> enabled = await Enable(admin, code);
        check(enabled.IsSuccess, enabled.Message);
        _recovery = [.. enabled.Value!.Codes];
        world.TwoFactorSecrets.AddRange(_recovery);
        check(_recovery.Distinct().Count() == 10 && _recovery.All(item => item.Length == 11 && item[5] == '-'), "Ten recovery codes are expected.");
        check((await admin.SendAsync<TwoFactorStatus>(NetworkMessageTypes.AdminTwoFactorStatus, new { })) is { IsEnabled: true, RecoveryCodesLeft: 10, EnabledAt: not null }, "The status must change.");
        check((await admin.SendAsync<AdminResult<TwoFactorSetup>>(NetworkMessageTypes.AdminTwoFactorBegin, new { })).ErrorCode == "TWO_FACTOR_ALREADY_ENABLED", "An active secret was replaced without turning it off.");

        string stored = await world.StoredTwoFactorTextAsync();
        check(stored.Split('\n').Length == 11, "One secret and ten codes must be stored.");
        foreach (string secret in _recovery.SelectMany(item => new[] { item, item.Replace("-", "", StringComparison.Ordinal) }).Append(setup.SecretBase32).Append(Convert.ToBase64String(_secret)))
            check(!stored.Contains(secret, StringComparison.Ordinal), "A secret can be read in the database.");
        check((await AuditAsync(admin, NetworkMessageTypes.AdminTwoFactorEnable)).Count == 1, "Turning on must be in the log.");

        await using RawClient replay = await server.ConnectMachineAsync(Machine);
        await replay.LoginAsync("hai-lop", Password);
        check((await replay.SendCodeAsync(code)).ErrorCode == TwoFactorErrorCodes.CodeAlreadyUsed, "The code that turned it on opened a login.");

        // begun, then left alone for more than ten minutes
        await using RawClient late = await LoggedInAsync(server, "hoi-lai");
        check((await late.StepUpAsync(Password)).IsSuccess, "Step-up failed.");
        string unused = (await late.SendAsync<AdminResult<TwoFactorSetup>>(NetworkMessageTypes.AdminTwoFactorBegin, new { })).Value!.SecretBase32;
        world.TwoFactorSecrets.Add(unused);
        _clock.Advance(TimeSpan.FromMinutes(11));
        check((await Enable(late, Totp.Compute(Base32.Decode(unused), Totp.StepAt(_clock.GetUtcNow())))).ErrorCode == "TWO_FACTOR_SETUP_EXPIRED", "An old QR code was accepted.");
    }

    private async Task LoggingIn()
    {
        await using var server = await TestServer.StartAsync(world, clock: _clock);
        await using RawClient admin = await server.ConnectMachineAsync(Machine);
        check((await admin.SendCodeAsync(Code())).ErrorCode == TwoFactorErrorCodes.LoginExpired, "A code without a password was looked at.");
        LoginResponse half = await admin.LoginAsync("hai-lop", Password);
        check(half is { IsSuccess: false, ErrorCode: TwoFactorErrorCodes.CodeRequired, SessionToken: null, User: null }, "The password alone must give nothing.");
        foreach (string type in new[] { NetworkMessageTypes.AdminMachineList, NetworkMessageTypes.AdminTwoFactorDisable, NetworkMessageTypes.AuthStepUp })
            check(await admin.ErrorAsync(type, new { }) == "ADMIN_AUTHORIZATION_REQUIRED", $"{type} between the two steps");

        check((await admin.SendCodeAsync(WrongCode())).ErrorCode == TwoFactorErrorCodes.CodeInvalid, "A wrong code must be refused.");
        string code = NextCode();
        LoginResponse whole = await admin.SendCodeAsync(code[..3] + " " + code[3..]);
        check(whole is { IsSuccess: true, SessionToken: not null, User.Role: UserRole.Administrator }, $"The right code was refused: {whole.ErrorCode}");
        check(await admin.ErrorAsync(NetworkMessageTypes.AdminMachineList, new { }) is null, "The login does not work.");
        check((await admin.SendCodeAsync(NextCode())).ErrorCode == TwoFactorErrorCodes.LoginExpired, "The second step can be done once.");

        // Asking again wants a code now, and not the one that was just used.
        check(await Save(admin) == TwoFactorErrorCodes.StepUpCode, "It must ask for a code.");
        check(!(await admin.StepUpAsync(Password)).IsSuccess, "The password was enough to confirm.");
        string again = NextCode();
        check((await admin.StepUpAsync(again)).IsSuccess && await Save(admin) is null, "The code was not accepted.");
        check((await admin.StepUpAsync(again)).ErrorCode == TwoFactorErrorCodes.CodeAlreadyUsed, "A code confirmed twice.");

        // The same code from eight windows at the same moment.
        var windows = new List<RawClient>();
        for (int i = 0; i < 8; i++)
        {
            windows.Add(await server.ConnectMachineAsync(Machine, "127.0.0." + (60 + i)));
            check((await windows[i].LoginAsync("hai-lop", Password)).ErrorCode == TwoFactorErrorCodes.CodeRequired, "Window " + i);
        }
        string shared = NextCode();
        SecondFactorResult[] together = await Task.WhenAll(windows.Select(_ => server.Services.TwoFactor.VerifyAsync(_account, shared)));
        check(together.Count(result => result == SecondFactorResult.Accepted) == 1 && together.Count(result => result == SecondFactorResult.AlreadyUsed) == 7, "One code was accepted more than once.");
        string raced = NextCode();
        LoginResponse[] logins = await Task.WhenAll(windows.Select(window => window.SendCodeAsync(raced)));
        check(logins.Count(login => login.IsSuccess) == 1, $"{logins.Count(login => login.IsSuccess)} windows got in with one code.");
        foreach (RawClient window in windows) await window.DisposeAsync();

        List<AdministrativeAuditSummary> log = await AuditAsync(admin, NetworkMessageTypes.AuthLogin, "hai-lop");
        check(log.Any(row => row.Succeeded && row.Description.Contains("có xác thực hai lớp", StringComparison.Ordinal)), "The full login is not in the log.");
        check(log.Any(row => !row.Succeeded && row.Description.Contains("sai mã xác thực", StringComparison.Ordinal)), "The wrong code is not in the log.");
    }

    private async Task RecoveryCodes()
    {
        await using var server = await TestServer.StartAsync(world, clock: _clock);
        await using RawClient admin = await server.ConnectMachineAsync(Machine);
        await admin.LoginAsync("hai-lop", Password);
        check((await admin.SendCodeAsync("AAAAA-AAAAA")).ErrorCode == TwoFactorErrorCodes.CodeInvalid, "An invented recovery code was accepted.");
        check((await admin.SendCodeAsync(" " + _recovery[0].ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal))).IsSuccess, "The recovery code must work however it is typed.");
        check((await admin.SendAsync<TwoFactorStatus>(NetworkMessageTypes.AdminTwoFactorStatus, new { })).RecoveryCodesLeft == 9, "One code less must be left.");

        await using RawClient second = await server.ConnectMachineAsync(Machine);
        await second.LoginAsync("hai-lop", Password);
        check((await second.SendCodeAsync(_recovery[0])).ErrorCode == TwoFactorErrorCodes.CodeInvalid, "A recovery code worked twice.");
        SecondFactorResult[] together = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => server.Services.TwoFactor.VerifyAsync(_account, _recovery[1])));
        check(together.Count(result => result == SecondFactorResult.AcceptedRecoveryCode) == 1, "A recovery code was used by two at the same moment.");

        check(await admin.ErrorAsync(NetworkMessageTypes.AdminTwoFactorNewRecoveryCodes, new { }) == TwoFactorErrorCodes.StepUpCode, "A new set must ask first.");
        check((await admin.StepUpAsync(NextCode())).IsSuccess, "Step-up failed.");
        var renewed = await admin.SendAsync<AdminResult<TwoFactorRecoveryCodes>>(NetworkMessageTypes.AdminTwoFactorNewRecoveryCodes, new { });
        check(renewed is { IsSuccess: true, Value.Codes.Count: 10 } && !renewed.Value.Codes.Intersect(_recovery).Any(), "A new set of ten is expected.");
        check((await second.SendCodeAsync(_recovery[2])).ErrorCode == TwoFactorErrorCodes.CodeInvalid, "An old recovery code still works.");
        _recovery = [.. renewed.Value!.Codes];
        world.TwoFactorSecrets.AddRange(_recovery);
        check((await second.SendCodeAsync(_recovery[0])).IsSuccess, "A new recovery code does not work.");
    }

    private async Task Guessing()
    {
        await using var server = await TestServer.StartAsync(world, clock: _clock);
        await using RawClient thief = await server.ConnectMachineAsync(Machine, "127.0.0.71");
        for (int i = 0; i < 5; i++)
        {
            check((await thief.LoginAsync("hai-lop", Password)).ErrorCode == TwoFactorErrorCodes.CodeRequired, "The password is right.");
            string? error = (await thief.SendCodeAsync(WrongCode())).ErrorCode;
            check(error == (i < 4 ? TwoFactorErrorCodes.CodeInvalid : "AUTH_RATE_LIMITED"), $"Guess {i + 1}: {error}");
        }

        await thief.LoginAsync("hai-lop", Password);
        check((await thief.SendCodeAsync(NextCode())).ErrorCode == "AUTH_RATE_LIMITED", "The right password reset the counter of the codes.");
        await using RawClient owner = await server.ConnectMachineAsync(Machine, "127.0.0.72");
        await owner.LoginAsync("hai-lop", Password);
        check((await owner.SendCodeAsync(NextCode())).IsSuccess, "The owner at another address was locked out.");
        _clock.Advance(TimeSpan.FromMinutes(15.1));
        await thief.LoginAsync("hai-lop", Password);
        check((await thief.SendCodeAsync(NextCode())).IsSuccess, "The block must end.");
    }

    private async Task Interrupted()
    {
        await using var server = await TestServer.StartAsync(world, clock: _clock);
        await using RawClient admin = await server.ConnectMachineAsync(Machine);
        await admin.LoginAsync("hai-lop", Password);
        _clock.Advance(TimeSpan.FromMinutes(5.1));
        check((await admin.SendCodeAsync(Code())).ErrorCode == TwoFactorErrorCodes.LoginExpired, "The second step stayed open.");

        await admin.LoginAsync("hai-lop", Password);
        server.Services.Sessions.RevokeAllForUser(_account); // what a lock or a new password does
        check(!(await admin.SendCodeAsync(NextCode())).IsSuccess, "Access taken away between the steps was given back.");

        await admin.LoginAsync("hai-lop", Password);
        await admin.ExchangeAsync(NetworkMessageTypes.AuthLogout, new { });
        check((await admin.SendCodeAsync(NextCode())).ErrorCode == TwoFactorErrorCodes.LoginExpired, "A cancelled login was completed.");
        await using (RawClient gone = await server.ConnectMachineAsync(Machine, "127.0.0.73")) await gone.LoginAsync("hai-lop", Password);
        await Task.Delay(500);

        await using RawClient client = await server.ConnectMachineAsync("MAY-CU", "127.0.0.74");
        check((await client.LoginAsync("hai-lop", Password)).ErrorCode == "AUTH_DEVICE_TYPE_MISMATCH", "A client machine must be refused before the code.");
        check((await client.SendCodeAsync(NextCode())).ErrorCode == TwoFactorErrorCodes.LoginExpired, "A client machine got to the second step.");

        await using RawClient reader = await LoggedInAsync(server, "hoi-lai");
        List<AdministrativeAuditSummary> log = await AuditAsync(reader, NetworkMessageTypes.AuthLogin, "hai-lop");
        check(log.Any(row => row.Description.Contains("không nhập mã", StringComparison.Ordinal) && row.Description.Contains("127.0.0.73", StringComparison.Ordinal)), "A login given up by closing the window is not in the log.");
    }

    private async Task OldClient()
    {
        await using var server = await TestServer.StartAsync(world, clock: _clock);
        await using RawClient old = await server.ConnectMachineAsync(Machine, greet: false);
        LoginResponse refused = await old.LoginAsync("hai-lop", Password);
        check(refused.ErrorCode == "AUTH_CLIENT_UPDATE_REQUIRED" && (await old.SendCodeAsync(NextCode())).ErrorCode == TwoFactorErrorCodes.LoginExpired, "An old client must be told to update.");
        check((await old.LoginAsync("hoi-lai", Password)).IsSuccess, "Without two-factor login an old client must keep working.");
        NetworkMessage asked = await old.ExchangeAsync(NetworkMessageTypes.AdminBlockPolicySave, new { });
        check(RawClient.CodeOrNull(asked) == TwoFactorErrorCodes.StepUpPassword && asked.Data.GetProperty("message").GetString()!.Contains("bản cũ", StringComparison.Ordinal), "The refusal must name the reason.");
    }

    private async Task TurningOff()
    {
        await using var server = await TestServer.StartAsync(world, clock: _clock);
        await using RawClient admin = await server.ConnectMachineAsync(Machine);
        await admin.LoginAsync("hai-lop", Password);
        check((await admin.SendCodeAsync(NextCode())).IsSuccess, "Login failed.");
        check(await admin.ErrorAsync(NetworkMessageTypes.AdminTwoFactorDisable, new { }) == TwoFactorErrorCodes.StepUpCode, "Turning off must ask for a code.");
        check((await admin.StepUpAsync(NextCode())).IsSuccess, "Step-up failed.");
        var off = await admin.SendAsync<AdminResult<TwoFactorStatus>>(NetworkMessageTypes.AdminTwoFactorDisable, new { });
        check(off is { IsSuccess: true, Value.IsEnabled: false } && await world.StoredTwoFactorTextAsync() == "", "Something was left behind.");
        check((await admin.SendAsync<AdminResult<TwoFactorStatus>>(NetworkMessageTypes.AdminTwoFactorDisable, new { })).ErrorCode == "TWO_FACTOR_NOT_ENABLED", "It was off already.");
        check((await AuditAsync(admin, NetworkMessageTypes.AdminTwoFactorDisable)).Count == 1, "Turning off must be in the log.");
        await using RawClient again = await server.ConnectMachineAsync(Machine);
        check((await again.LoginAsync("hai-lop", Password)).IsSuccess, "The password must be enough again.");
    }

    /// <summary>Saves a real policy; returns the refusal, or null when it is stored.</summary>
    private static async Task<string?> Save(RawClient client)
    {
        NetworkMessage reply = await client.ExchangeAsync(NetworkMessageTypes.AdminBlockPolicySave, new SaveBlockPolicyRequest(null, "tro-choi-thu"));
        return RawClient.CodeOrNull(reply) ?? (reply.Data.GetProperty("isSuccess").GetBoolean() ? null : reply.Data.GetProperty("errorCode").GetString());
    }

    private static Task<AdminResult<TwoFactorRecoveryCodes>> Enable(RawClient client, string code) =>
        client.SendAsync<AdminResult<TwoFactorRecoveryCodes>>(NetworkMessageTypes.AdminTwoFactorEnable, new SecondFactorRequest(code));

    private async Task<RawClient> LoggedInAsync(TestServer server, string username)
    {
        RawClient admin = await server.ConnectMachineAsync(Machine);
        LoginResponse login = await admin.LoginAsync(username, Password);
        check(login.IsSuccess, $"Login of {username}: {login.ErrorCode}");
        return admin;
    }

    private static async Task<List<AdministrativeAuditSummary>> AuditAsync(RawClient admin, string action, string? username = null) =>
        [.. (await admin.SendAsync<List<AdministrativeAuditSummary>>(NetworkMessageTypes.AdminAuditList, new { }))
            .Where(row => row.Action == action && (username is null || row.AdministratorUsername == username))];
}
