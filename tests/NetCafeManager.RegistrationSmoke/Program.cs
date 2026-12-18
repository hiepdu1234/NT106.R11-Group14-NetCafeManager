using System.Text.Json;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Authentication.Registration;
using NetCafeManager.Shared.Authentication;

var cases = new List<(string Name, Func<Task> Run)>();
void Add(string name, Func<Task> run) => cases.Add((name, run));
void Check(bool ok, string message = "Assertion failed")
{
    if (!ok) throw new InvalidOperationException(message);
}
async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
string WrongOtp(string valid) => valid == "000000" ? "000001" : "000000";
async Task<T[]> ParallelAsync<T>(int count, Func<int, Task<T>> action)
{
    var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<T>[] tasks = Enumerable.Range(0, count).Select(i => Task.Run(async () =>
    {
        await start.Task;
        return await action(i);
    })).ToArray();
    start.SetResult(true);
    return await Task.WhenAll(tasks);
}

Add("request sends six random digits, stores HMAC only, no account", async () =>
{
    var f = new Fixture();
    var response = await f.RequestAsync();
    Check(response.IsSuccess && response.RegistrationId is not null);
    Check(f.Sender.Sent.Count == 1 && f.Repository.Accounts.Count == 0);
    string otp = f.Sender.Sent.Single().Otp;
    Check(otp.Length == 6 && otp.All(char.IsAsciiDigit));
    var saved = f.Repository.Challenges.Single();
    Check(Convert.FromBase64String(saved.OtpHashBase64).Length == 32);
    Check(saved.OtpHashBase64 != otp && saved.IsDelivered);
    Check(saved.ExpiresAtUtc - saved.CreatedAtUtc == TimeSpan.FromMinutes(5));
    Check(saved.ResendAvailableAtUtc - saved.CreatedAtUtc == TimeSpan.FromSeconds(30));
});
Add("invalid profile rejected before email or repository state", async () =>
{
    var f = new Fixture();
    var invalid = new[]
    {
        new RequestRegistrationOtpRequest("", "client", "x@example.test"),
        new RequestRegistrationOtpRequest(new string('a', 101), "client", "x@example.test"),
        new RequestRegistrationOtpRequest("Name", "ab", "x@example.test"),
        new RequestRegistrationOtpRequest("Name", new string('a', 51), "x@example.test"),
        new RequestRegistrationOtpRequest("Name", "bad name", "x@example.test"),
        new RequestRegistrationOtpRequest("Name", "bad\nname", "x@example.test"),
        new RequestRegistrationOtpRequest("Name", "client", "bad"),
        new RequestRegistrationOtpRequest("Name", "client", "Display <x@example.test>"),
        new RequestRegistrationOtpRequest("Name", "client", null!),
        new RequestRegistrationOtpRequest(null!, "client", "x@example.test")
    };
    foreach (var request in invalid) Check(!(await f.Service.RequestOtpAsync(request)).IsSuccess);
    Check(f.Sender.Sent.Count == 0 && f.Repository.Challenges.Count == 0);
});
Add("normalizes outer profile whitespace", async () =>
{
    var f = new Fixture();
    await f.Service.RequestOtpAsync(new(" Name ", " client ", " client@example.test "));
    var saved = f.Repository.Challenges.Single();
    Check(saved.FullName == "Name" && saved.Username == "client" && saved.Email == "client@example.test");
});
Add("duplicate username and email have same public response as new identity", async () =>
{
    var f = new Fixture();
    await f.Repository.AddExistingAsync("CLIENT", "client@example.test");
    var duplicate = await f.Service.RequestOtpAsync(new("Name", "client", "new@example.test"));
    var duplicateEmail = await f.Service.RequestOtpAsync(new("Name", "newclient", "CLIENT@example.test"));
    var fresh = await f.Service.RequestOtpAsync(f.Profile("new"));
    Check(duplicate.IsSuccess && duplicateEmail.IsSuccess && fresh.IsSuccess);
    Check(duplicate.Message == fresh.Message && duplicate.ErrorCode == fresh.ErrorCode);
    Check(duplicate.ExpiresAtUtc == fresh.ExpiresAtUtc);
    Check(f.Sender.Sent.Count == 1);
    Check(f.Repository.Challenges.All(x => x.Id != duplicate.RegistrationId));
});
Add("cooldown cannot send twice and does not invalidate first challenge", async () =>
{
    var f = new Fixture();
    var original = await f.RequestAsync();
    await f.RequestAsync();
    Check(f.Sender.Sent.Count == 1 && f.Repository.Challenges.Count == 1);
    Check((await f.Service.VerifyOtpAsync(new(original.RegistrationId!.Value, f.Sender.Sent[0].Otp))).IsSuccess);
});
Add("resend after 30 seconds invalidates previous challenge", async () =>
{
    var f = new Fixture();
    var first = await f.RequestAsync();
    f.Clock.Advance(TimeSpan.FromSeconds(30));
    var second = await f.RequestAsync();
    Check(f.Sender.Sent.Count == 2);
    Check(!(await f.Service.VerifyOtpAsync(new(first.RegistrationId!.Value, f.Sender.Sent[0].Otp))).IsSuccess);
    Check((await f.Service.VerifyOtpAsync(new(second.RegistrationId!.Value, f.Sender.Sent[1].Otp))).IsSuccess);
});
Add("expiry boundary is exclusive at five minutes", async () =>
{
    var f = new Fixture();
    var request = await f.RequestAsync();
    f.Clock.Advance(TimeSpan.FromMinutes(5));
    Check(!(await f.Service.VerifyOtpAsync(new(request.RegistrationId!.Value, f.Sender.Sent[0].Otp))).IsSuccess);
});
Add("five failed attempts lock challenge even with correct sixth OTP", async () =>
{
    var f = new Fixture();
    var request = await f.RequestAsync();
    string otp = f.Sender.Sent[0].Otp;
    for (int i = 0; i < 5; i++)
        Check(!(await f.Service.VerifyOtpAsync(new(request.RegistrationId!.Value, WrongOtp(otp)))).IsSuccess);
    Check(f.Repository.Challenges.Single().FailedAttempts == 5);
    Check(!(await f.Service.VerifyOtpAsync(new(request.RegistrationId!.Value, otp))).IsSuccess);
});
Add("malformed OTP also consumes an attempt", async () =>
{
    var f = new Fixture();
    var request = await f.RequestAsync();
    Check(!(await f.Service.VerifyOtpAsync(new(request.RegistrationId!.Value, "１２３４５６"))).IsSuccess);
    Check(!(await f.Service.VerifyOtpAsync(new(request.RegistrationId!.Value, null!))).IsSuccess);
    Check(f.Repository.Challenges.Single().FailedAttempts == 2);
});
Add("lockout cannot be bypassed by requesting another ID during five minutes", async () =>
{
    var f = new Fixture();
    var request = await f.RequestAsync();
    for (int i = 0; i < 5; i++)
        await f.Service.VerifyOtpAsync(new(request.RegistrationId!.Value, WrongOtp(f.Sender.Sent[0].Otp)));
    f.Clock.Advance(TimeSpan.FromSeconds(30));
    await f.RequestAsync();
    Check(f.Sender.Sent.Count == 1);
    f.Clock.Advance(TimeSpan.FromMinutes(5));
    var next = await f.RequestAsync();
    Check(f.Sender.Sent.Count == 2);
    Check((await f.Service.VerifyOtpAsync(new(next.RegistrationId!.Value, f.Sender.Sent.Last().Otp))).IsSuccess);
});
Add("newer unrelated identity cannot hide an older email lockout", async () =>
{
    var f = new Fixture();
    var locked = await f.RequestAsync();
    for (int i = 0; i < 5; i++)
        await f.Service.VerifyOtpAsync(new(locked.RegistrationId!.Value, WrongOtp(f.Sender.Sent[0].Otp)));
    f.Clock.Advance(TimeSpan.FromSeconds(1));
    await f.Service.RequestOtpAsync(f.Profile("other"));
    f.Clock.Advance(TimeSpan.FromSeconds(30));
    await f.Service.RequestOtpAsync(new("Name", "clientother", "client@example.test"));
    Check(f.Sender.Sent.Count == 2, "An unrelated newer row masked the lockout");
});
Add("OTP may be verified only once, and proof is stored as HMAC", async () =>
{
    var f = new Fixture();
    var request = await f.RequestAsync();
    var first = await f.Service.VerifyOtpAsync(new(request.RegistrationId!.Value, f.Sender.Sent[0].Otp));
    Check(first.IsSuccess && first.VerificationToken is { Length: 64 });
    Check(!(await f.Service.VerifyOtpAsync(new(request.RegistrationId!.Value, f.Sender.Sent[0].Otp))).IsSuccess);
    Check(f.Repository.Challenges.Single().VerificationTokenHashBase64 != first.VerificationToken);
});
Add("unverified challenge cannot create any account or run PBKDF2", async () =>
{
    var f = new Fixture();
    var request = await f.RequestAsync();
    var result = await f.Service.CompleteAsync(new(request.RegistrationId!.Value, new string('A', 64), "Password!123", "Password!123"));
    Check(!result.IsSuccess && f.Repository.Accounts.Count == 0 && f.Hasher.Calls == 0);
});
Add("valid completion produces Client, zero balance and real PBKDF2", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    Check((await f.Service.CompleteAsync(f.Completion(proof))).IsSuccess);
    var account = f.Repository.Accounts.Single();
    Check(account.Role == UserRole.Client && account.Balance == 0m && account.EmailVerified && account.IsActive);
    Check(account.PasswordHash.Iterations == 600_000);
    Check(f.Hasher.VerifyPassword("Password!123", account.PasswordHash));
    string state = JsonSerializer.Serialize(new { f.Repository.Accounts, f.Repository.Challenges });
    Check(!state.Contains("Password!123") && !state.Contains(proof.VerificationToken!));
});
Add("password lengths 8 and 64 are accepted", async () =>
{
    foreach (int length in new[] { 8, 64 })
    {
        var f = new Fixture();
        var proof = await f.VerifiedAsync();
        Check((await f.Service.CompleteAsync(f.Completion(proof, new string('a', length)))).IsSuccess);
    }
});
Add("password lengths 7 and 65 and whitespace are rejected without consuming proof", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    foreach (string password in new[] { "1234567", new string('a', 65), new string(' ', 8) })
        Check(!(await f.Service.CompleteAsync(f.Completion(proof, password))).IsSuccess);
    Check(f.Hasher.Calls == 0 && !f.Repository.Challenges.Single().IsUsed);
    Check((await f.Service.CompleteAsync(f.Completion(proof))).IsSuccess);
});
Add("password is not trimmed and confirmation uses exact comparison", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    var wrong = f.Completion(proof) with { ConfirmPassword = "password!123" };
    Check(!(await f.Service.CompleteAsync(wrong)).IsSuccess);
    const string spaced = " Password!123 ";
    Check((await f.Service.CompleteAsync(f.Completion(proof, spaced))).IsSuccess);
    Check(f.Hasher.VerifyPassword(spaced, f.Repository.Accounts.Single().PasswordHash));
    Check(!f.Hasher.VerifyPassword(spaced.Trim(), f.Repository.Accounts.Single().PasswordHash));
});
Add("malformed, wrong and cross-challenge proofs rejected before hashing", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    var complete = f.Completion(proof);
    string changed = (proof.VerificationToken![0] == 'A' ? "B" : "A") + proof.VerificationToken[1..];
    foreach (var request in new[]
    {
        complete with { VerificationToken = changed },
        complete with { VerificationToken = "bad" },
        complete with { RegistrationId = Guid.NewGuid() },
        complete with { VerificationToken = null! }
    }) Check(!(await f.Service.CompleteAsync(request)).IsSuccess);
    Check(f.Hasher.Calls == 0);
});
Add("proof expires at original OTP deadline", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    f.Clock.Advance(TimeSpan.FromMinutes(5));
    Check(!(await f.Service.CompleteAsync(f.Completion(proof))).IsSuccess);
    Check(f.Hasher.Calls == 0);
});
Add("completed registration cannot be replayed", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    Check((await f.Service.CompleteAsync(f.Completion(proof))).IsSuccess);
    Check(!(await f.Service.CompleteAsync(f.Completion(proof))).IsSuccess);
    Check(f.Repository.Accounts.Count == 1 && f.Hasher.Calls == 1);
});
Add("parallel request from two services sends only one OTP", async () =>
{
    var f = new Fixture();
    var other = f.NewService();
    var results = await ParallelAsync(20, i => (i % 2 == 0 ? f.Service : other).RequestOtpAsync(f.Profile()));
    Check(results.All(x => x.IsSuccess) && f.Sender.Sent.Count == 1 && f.Repository.Challenges.Count == 1);
});
Add("parallel OTP verification issues exactly one proof", async () =>
{
    var f = new Fixture();
    var request = await f.RequestAsync();
    var results = await ParallelAsync(20, _ =>
        f.Service.VerifyOtpAsync(new(request.RegistrationId!.Value, f.Sender.Sent[0].Otp)));
    Check(results.Count(x => x.IsSuccess) == 1);
});
Add("parallel completion across two services creates and hashes only once", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    var other = f.NewService();
    var results = await ParallelAsync(20, i =>
        (i % 2 == 0 ? f.Service : other).CompleteAsync(f.Completion(proof)));
    Check(results.Count(x => x.IsSuccess) == 1 && f.Repository.Accounts.Count == 1 && f.Hasher.Calls == 1);
});
Add("account created by Admin while OTP pending is rechecked", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    await f.Repository.AddExistingAsync("CLIENT", "another@example.test");
    Check(!(await f.Service.CompleteAsync(f.Completion(proof))).IsSuccess);
    Check(f.Repository.Accounts.Count == 1 && f.Hasher.Calls == 0);
});
Add("atomic database uniqueness conflict is handled", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    f.Repository.ForceCreateConflict = true;
    Check(!(await f.Service.CompleteAsync(f.Completion(proof))).IsSuccess);
    Check(f.Repository.Accounts.Count == 0 && f.Repository.Challenges.Single().IsUsed);
});
Add("SMTP failure is generic and undelivered OTP is unusable", async () =>
{
    var f = new Fixture();
    f.Sender.Fail = true;
    var result = await f.RequestAsync();
    Check(result.IsSuccess && !f.Repository.Challenges.Single().IsDelivered);
    Check(!(await f.Service.VerifyOtpAsync(new(result.RegistrationId!.Value, f.Sender.Sent[0].Otp))).IsSuccess);
});
Add("SMTP cancellation leaves code pending, never active", async () =>
{
    var f = new Fixture();
    f.Sender.Cancel = true;
    await Throws<OperationCanceledException>(() => f.RequestAsync());
    var pending = f.Repository.Challenges.Single();
    Check(!pending.IsDelivered);
    Check(!(await f.Service.VerifyOtpAsync(new(pending.Id, f.Sender.Sent[0].Otp))).IsSuccess);
});
Add("OTP cannot be verified while delivery is still pending", async () =>
{
    var f = new Fixture();
    f.Sender.AfterSend = async () =>
    {
        var pending = f.Repository.Challenges.Single();
        Check(!(await f.Service.VerifyOtpAsync(new(pending.Id, f.Sender.Sent[0].Otp))).IsSuccess);
        Check(pending.FailedAttempts == 0);
    };
    var result = await f.RequestAsync();
    Check((await f.Service.VerifyOtpAsync(new(result.RegistrationId!.Value, f.Sender.Sent[0].Otp))).IsSuccess);
});
Add("late SMTP success cannot reactivate a challenge invalidated by resend", async () =>
{
    var f = new Fixture();
    RegistrationResponse? newer = null;
    f.Sender.AfterSend = async () =>
    {
        if (f.Sender.Sent.Count != 1) return;
        f.Clock.Advance(TimeSpan.FromSeconds(30));
        newer = await f.RequestAsync();
    };
    var first = await f.RequestAsync();
    Check(newer is not null && f.Sender.Sent.Count == 2);
    var firstState = f.Repository.Challenges.Single(x => x.Id == first.RegistrationId);
    Check(firstState.IsUsed && !firstState.IsDelivered);
    Check((await f.Service.VerifyOtpAsync(new(newer!.RegistrationId!.Value, f.Sender.Sent.Last().Otp))).IsSuccess);
});
Add("expiry is rechecked after PBKDF2", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    f.Hasher.BeforeHash = () => f.Clock.Advance(TimeSpan.FromMinutes(5));
    Check(!(await f.Service.CompleteAsync(f.Completion(proof))).IsSuccess);
    Check(f.Repository.Accounts.Count == 0);
});
Add("cancellation during hashing cannot commit a new account", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    using var cts = new CancellationTokenSource();
    f.Hasher.BeforeHash = () => cts.Cancel();
    await Throws<OperationCanceledException>(() => f.Service.CompleteAsync(f.Completion(proof), cts.Token));
    Check(f.Repository.Accounts.Count == 0 && !f.Repository.Challenges.Single().IsUsed);
});
Add("failure saving consumed OTP rolls back account and proof together", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    f.Repository.FailOnConsume = true;
    await Throws<InvalidOperationException>(() => f.Service.CompleteAsync(f.Completion(proof)));
    Check(f.Repository.Accounts.Count == 0 && !f.Repository.Challenges.Single().IsUsed);
    f.Repository.FailOnConsume = false;
    Check((await f.Service.CompleteAsync(f.Completion(proof))).IsSuccess);
});
Add("secret is copied, not caller-owned", async () =>
{
    var f = new Fixture();
    var request = await f.RequestAsync();
    Array.Fill(f.Secret, (byte)0);
    Check((await f.Service.VerifyOtpAsync(new(request.RegistrationId!.Value, f.Sender.Sent[0].Otp))).IsSuccess);
});
Add("short HMAC secret and invalid SMTP modes are rejected", () =>
{
    var f = new Fixture();
    bool rejected = false;
    try { _ = new RegistrationService(f.Repository, f.Sender, f.Hasher, new byte[16]); }
    catch (ArgumentException) { rejected = true; }
    Check(rejected);
    rejected = false;
    try { _ = new MailKitRegistrationCodeSender(new("smtp.example.test", 587, SmtpSecurityMode.Auto, "", "", "a@example.test", "NetCafe")); }
    catch (ArgumentException) { rejected = true; }
    Check(rejected);
    _ = new MailKitRegistrationCodeSender(new("smtp.example.test", 587, SmtpSecurityMode.StartTls, "", "", "a@example.test", "NetCafe"));
    return Task.CompletedTask;
});
Add("credential DTO ToString redacts OTP, password and proof", () =>
{
    const string otp = "654321", password = "DontLogMe!123", proof = "private-proof";
    Check(!new VerifyRegistrationOtpRequest(Guid.NewGuid(), otp).ToString().Contains(otp));
    var request = new CompleteRegistrationRequest(Guid.NewGuid(), proof, password, password);
    Check(!request.ToString().Contains(password) && !request.ToString().Contains(proof));
    Check(!new RegistrationResponse(true, null, "ok", VerificationToken: proof).ToString().Contains(proof));
    return Task.CompletedTask;
});
Add("wire payload cannot choose Administrator or nonzero balance", async () =>
{
    var f = new Fixture();
    var verified = await f.VerifiedAsync();
    string wire = JsonSerializer.Serialize(new
    {
        RegistrationId = verified.RegistrationId!.Value,
        VerificationToken = verified.VerificationToken,
        Password = "Password!123", ConfirmPassword = "Password!123",
        Role = "Administrator", Balance = 999999999m, IsActive = false
    });
    var request = JsonSerializer.Deserialize<CompleteRegistrationRequest>(wire)!;
    Check((await f.Service.CompleteAsync(request)).IsSuccess);
    var account = f.Repository.Accounts.Single();
    Check(account.Role == UserRole.Client && account.Balance == 0 && account.IsActive);
});
Add("proof for another real challenge cannot be substituted", async () =>
{
    var f = new Fixture();
    var first = await f.VerifiedAsync();
    var second = await f.Service.RequestOtpAsync(f.Profile("second"));
    var verifiedSecond = await f.Service.VerifyOtpAsync(new(second.RegistrationId!.Value, f.Sender.Sent.Last().Otp));
    var swapped = f.Completion(first) with { RegistrationId = second.RegistrationId.Value };
    Check(!(await f.Service.CompleteAsync(swapped)).IsSuccess);
    Check((await f.Service.CompleteAsync(f.Completion(first))).IsSuccess);
    Check((await f.Service.CompleteAsync(f.Completion(verifiedSecond))).IsSuccess);
    Check(f.Repository.Accounts.Count == 2);
});
Add("corrupted stored OTP hash fails closed", async () =>
{
    var f = new Fixture();
    var request = await f.RequestAsync();
    await f.Repository.ExecuteAsync(async (tx, ct) =>
    {
        var saved = await tx.FindAsync(request.RegistrationId!.Value, ct);
        await tx.SaveAsync(saved! with { OtpHashBase64 = "invalid-base64" }, ct);
        return true;
    });
    Check(!(await f.Service.VerifyOtpAsync(new(request.RegistrationId!.Value, f.Sender.Sent[0].Otp))).IsSuccess);
    Check(f.Repository.Challenges.Single().FailedAttempts == 1);
});
Add("registered hash works with existing login, Client role and logout", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    Check((await f.Service.CompleteAsync(f.Completion(proof))).IsSuccess);
    var created = f.Repository.Accounts.Single();
    var accounts = new InMemoryUserAccountRepository([new UserAccount
    {
        Id = created.Id, Username = created.Username, PasswordHash = created.PasswordHash,
        Role = created.Role, Balance = created.Balance, IsActive = created.IsActive
    }]);
    var auth = new AuthenticationService(accounts, f.Hasher, new SessionManager(), f.Clock);
    Check(!(await auth.LoginAsync(new(created.Username, "wrong-password"))).IsSuccess);
    var login = await auth.LoginAsync(new(created.Username, "Password!123"));
    Check(login.IsSuccess && login.User!.Role == UserRole.Client && login.User.Balance == 0m);
    Check(auth.TryValidateSession(login.SessionToken!, out _));
    Check(auth.Logout(login.SessionToken!));
    Check(!auth.TryValidateSession(login.SessionToken!, out _));
});
Add("existing login still rejects locked accounts and expired sessions", async () =>
{
    var f = new Fixture();
    var proof = await f.VerifiedAsync();
    await f.Service.CompleteAsync(f.Completion(proof));
    var created = f.Repository.Accounts.Single();
    var locked = new UserAccount
    {
        Id = created.Id, Username = created.Username, PasswordHash = created.PasswordHash,
        Role = created.Role, Balance = 0m, IsActive = false
    };
    var auth = new AuthenticationService(new InMemoryUserAccountRepository([locked]),
        f.Hasher, new SessionManager(), f.Clock);
    Check(!(await auth.LoginAsync(new(created.Username, "Password!123"))).IsSuccess);
    locked.IsActive = true;
    var login = await auth.LoginAsync(new(created.Username, "Password!123"));
    Check(login.IsSuccess);
    f.Clock.Advance(TimeSpan.FromHours(8));
    Check(!auth.TryValidateSession(login.SessionToken!, out _));
});
Add("pre-cancelled request does not send or save", async () =>
{
    var f = new Fixture();
    using var cts = new CancellationTokenSource();
    cts.Cancel();
    await Throws<OperationCanceledException>(() => f.Service.RequestOtpAsync(f.Profile(), cts.Token));
    Check(f.Repository.Challenges.Count == 0 && f.Sender.Sent.Count == 0);
});

int failed = 0;
foreach (var test in cases)
{
    try { await test.Run(); Console.WriteLine("PASS " + test.Name); }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine("FAIL " + test.Name + " [" + ex.GetType().Name + "]: " + ex.Message);
    }
}
Console.WriteLine($"Registration core: {cases.Count - failed}/{cases.Count} passed. No SQL Server or email network used.");
Environment.ExitCode = failed == 0 ? 0 : 1;

