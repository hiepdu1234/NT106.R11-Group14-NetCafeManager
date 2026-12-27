using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Authentication.Registration;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

var tests = new List<(string Name, Func<Task> Run)>();
void Add(string name, Action run) => tests.Add((name, () => { run(); return Task.CompletedTask; }));
void AddAsync(string name, Func<Task> run) => tests.Add((name, run));
void Check(bool ok, string message = "Assertion failed")
{
    if (!ok) throw new InvalidOperationException(message);
}
T Throws<T>(Action run) where T : Exception
{
    try { run(); } catch (T error) { return error; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
Dictionary<string, string?> EnvironmentValues() => new()
{
    ["NETCAFE_DB_CONNECTION"] = "Server=127.0.0.1,1;Database=NetCafeManager_CI;User ID=test-only;Password=DB-test-marker;Encrypt=True;TrustServerCertificate=True;Connect Timeout=1",
    ["NETCAFE_SMTP_HOST"] = "127.0.0.1",
    ["NETCAFE_SMTP_PORT"] = "1",
    ["NETCAFE_SMTP_USERNAME"] = "test-smtp-user",
    ["NETCAFE_SMTP_PASSWORD"] = "SMTP-test-marker",
    ["NETCAFE_SMTP_FROM"] = "no-reply@example.test",
    ["NETCAFE_OTP_HASH_SECRET_BASE64"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
};
ServerAuthenticationConfiguration Load(Dictionary<string, string?> values) =>
    ServerAuthenticationConfiguration.Load(key => values.GetValueOrDefault(key));
SmtpOptions Smtp() => new("localhost", 587, SmtpSecurityMode.StartTls, "", "", "test@example.test", "NetCafeManager");

Add("configuration defaults preserve current policy and registration stays disabled", () =>
{
    using var options = Load(EnvironmentValues());
    Check(options.Smtp.SecurityMode == SmtpSecurityMode.StartTls && !options.RegistrationEnabled);
    Check(options.PasswordHashIterations == Pbkdf2PasswordHasher.DefaultIterations);
});
Add("configuration supports explicit SSL and bounded PBKDF2 settings", () =>
{
    var values = EnvironmentValues(); values["NETCAFE_SMTP_SECURITY"] = "sslonconnect";
    values["NETCAFE_PBKDF2_ITERATIONS"] = Pbkdf2PasswordHasher.MinimumAcceptedIterations.ToString();
    values["NETCAFE_REGISTRATION_ENABLED"] = "true";
    using var options = Load(values);
    Check(options.Smtp.SecurityMode == SmtpSecurityMode.SslOnConnect && options.RegistrationEnabled);
    Check(options.PasswordHashIterations == Pbkdf2PasswordHasher.MinimumAcceptedIterations);
});
Add("invalid SMTP security modes fail during configuration without network", () =>
{
    foreach (string mode in new[] { "Auto", "None", "0", "999", "StartTlsWhenAvailable" })
    {
        var values = EnvironmentValues(); values["NETCAFE_SMTP_SECURITY"] = mode;
        Throws<InvalidOperationException>(() => Load(values));
    }
});
Add("invalid port and PBKDF2 values fail before startup", () =>
{
    foreach (var pair in new[] { ("NETCAFE_SMTP_PORT", "0"), ("NETCAFE_SMTP_PORT", "65536"),
        ("NETCAFE_PBKDF2_ITERATIONS", "1"), ("NETCAFE_PBKDF2_ITERATIONS", "2147483648") })
    {
        var values = EnvironmentValues(); values[pair.Item1] = pair.Item2;
        Throws<InvalidOperationException>(() => Load(values));
    }
});
Add("missing required settings name only the setting, never its value", () =>
{
    foreach (string key in new[] { "NETCAFE_DB_CONNECTION", "NETCAFE_SMTP_HOST", "NETCAFE_SMTP_FROM", "NETCAFE_OTP_HASH_SECRET_BASE64" })
    {
        var values = EnvironmentValues(); values.Remove(key);
        Exception error = Throws<InvalidOperationException>(() => Load(values));
        Check(error.Message.Contains(key) && !error.ToString().Contains("SMTP-test-marker"));
    }
});
Add("registration flag is explicit and rejects ambiguous values", () =>
{
    foreach (string raw in new[] { "yes", "1", "enabled", "" })
    {
        var values = EnvironmentValues(); values["NETCAFE_REGISTRATION_ENABLED"] = raw;
        Throws<InvalidOperationException>(() => Load(values));
    }
});
Add("invalid SQL configuration does not echo connection input", () =>
{
    var values = EnvironmentValues(); values["NETCAFE_DB_CONNECTION"] = "BadKeyword=private-marker";
    Exception error = Throws<InvalidOperationException>(() => Load(values));
    Check(!error.ToString().Contains("private-marker") && error.InnerException is null);
    values["NETCAFE_DB_CONNECTION"] = "Server=localhost";
    Throws<InvalidOperationException>(() => Load(values));
});
Add("invalid and short HMAC secrets are rejected without disclosure", () =>
{
    foreach (string raw in new[] { "secret-invalid-base64", Convert.ToBase64String(new byte[31]) })
    {
        var values = EnvironmentValues(); values["NETCAFE_OTP_HASH_SECRET_BASE64"] = raw;
        Exception error = Throws<InvalidOperationException>(() => Load(values));
        Check(!error.ToString().Contains(raw));
    }
});
Add("configuration and SMTP record string representations redact credentials", () =>
{
    var values = EnvironmentValues(); using var options = Load(values);
    string printed = options + " " + options.Smtp;
    foreach (string key in new[] { "NETCAFE_DB_CONNECTION", "NETCAFE_SMTP_USERNAME", "NETCAFE_SMTP_PASSWORD", "NETCAFE_OTP_HASH_SECRET_BASE64" })
        Check(!printed.Contains(values[key]!));
});
Add("secret copies are isolated and disposal is idempotent", () =>
{
    var values = EnvironmentValues(); var options = Load(values);
    byte[] first = options.CopyOtpHashSecret(); first[0] ^= 0xff;
    byte[] second = options.CopyOtpHashSecret();
    Check(Convert.ToBase64String(second) == values["NETCAFE_OTP_HASH_SECRET_BASE64"]);
    CryptographicOperations.ZeroMemory(first); CryptographicOperations.ZeroMemory(second);
    options.Dispose(); options.Dispose();
    Throws<ObjectDisposedException>(() => options.CopyOtpHashSecret());
});
Add("SMTP validator rejects header injection, malformed address and URI hosts", () =>
{
    foreach (SmtpOptions options in new[] { Smtp() with { FromEmail = "x@example.test\r\nBcc: other@example.test" },
        Smtp() with { FromEmail = "Display <x@example.test>" }, Smtp() with { FromName = "x\r\ny" },
        Smtp() with { Host = "https://smtp.example.test" }, Smtp() with { Host = "smtp example.test" } })
        Throws<ArgumentException>(() => SmtpOptionsValidator.ValidateForOtp(options));
});
Add("SMTP credentials must form a complete pair and preserve password whitespace", () =>
{
    Throws<ArgumentException>(() => SmtpOptionsValidator.ValidateForOtp(Smtp() with { Username = "user" }));
    Throws<ArgumentException>(() => SmtpOptionsValidator.ValidateForOtp(Smtp() with { Password = "password" }));
    var values = EnvironmentValues(); values["NETCAFE_SMTP_PASSWORD"] = " password with spaces ";
    using var options = Load(values); Check(options.Smtp.Password == values["NETCAFE_SMTP_PASSWORD"]);
});
Add("both OTP senders enforce explicit TLS when used outside the host factory", () =>
{
    foreach (SmtpSecurityMode mode in new[] { SmtpSecurityMode.Auto, (SmtpSecurityMode)999 })
    {
        Throws<ArgumentException>(() => new MailKitRegistrationCodeSender(Smtp() with { SecurityMode = mode }));
        Throws<ArgumentException>(() => new MailKitPasswordResetCodeSender(Smtp() with { SecurityMode = mode }));
    }
});
AddAsync("both OTP senders reject malformed codes before network access", async () =>
{
    foreach (string otp in new[] { "12345", "1234567", "１２３４５６", "12\r\n34" })
    {
        bool regRejected = false, resetRejected = false;
        try { await new MailKitRegistrationCodeSender(Smtp()).SendAsync("a@example.test", otp, DateTimeOffset.UtcNow); }
        catch (ArgumentException) { regRejected = true; }
        try { await new MailKitPasswordResetCodeSender(Smtp()).SendAsync("a@example.test", otp, DateTimeOffset.UtcNow); }
        catch (ArgumentException) { resetRejected = true; }
        Check(regRejected && resetRejected);
    }
});
Add("host constructs existing handlers without opening DB or SMTP connections", () =>
{
    using var options = Load(EnvironmentValues());
    var host = ServerAuthenticationHost.CreateForSqlServer(options);
    Check(host.LoginHandler is not null && host.PasswordResetHandler is not null);
    Check(host.RegistrationHandler is null && host.Services.Registration is null);
});
Add("enabling registration without SQL adapter fails closed", () =>
{
    var values = EnvironmentValues(); values["NETCAFE_REGISTRATION_ENABLED"] = "true";
    using var options = Load(values);
    Throws<InvalidOperationException>(() => ServerAuthenticationHost.CreateForSqlServer(options));
});
Add("host enables registration only with flag and supplied repository", () =>
{
    var values = EnvironmentValues(); values["NETCAFE_REGISTRATION_ENABLED"] = "true";
    using var options = Load(values);
    var host = ServerAuthenticationHost.CreateForSqlServer(options, new MemoryRegistrationRepository());
    Check(host.RegistrationHandler is not null && host.Services.Registration is not null);
    values["NETCAFE_REGISTRATION_ENABLED"] = "false";
    using var disabled = Load(values);
    Check(ServerAuthenticationHost.CreateForSqlServer(disabled, new MemoryRegistrationRepository()).RegistrationHandler is null);
});
Add("authentication setup rejects half-wired registration dependencies", () =>
{
    var values = EnvironmentValues(); byte[] secret = RandomNumberGenerator.GetBytes(32);
    Throws<ArgumentException>(() => AuthenticationSetup.CreateServicesForSqlServer(values["NETCAFE_DB_CONNECTION"]!,
        new ResetSender(), secret, registrationRepository: new MemoryRegistrationRepository()));
    Throws<ArgumentException>(() => AuthenticationSetup.CreateServicesForSqlServer(values["NETCAFE_DB_CONNECTION"]!,
        new ResetSender(), secret, registrationCodeSender: new CapturingSender()));
    CryptographicOperations.ZeroMemory(secret);
});
AddAsync("production composition hook completes registration using the supplied adapter", async () =>
{
    var f = new Fixture(); var values = EnvironmentValues();
    var services = AuthenticationSetup.CreateServicesForSqlServer(values["NETCAFE_DB_CONNECTION"]!, new ResetSender(),
        f.Secret, f.Clock, Pbkdf2PasswordHasher.MinimumAcceptedIterations, f.Repository, f.Sender);
    RegistrationResponse issued = await services.Registration!.RequestOtpAsync(f.Profile());
    RegistrationResponse verified = await services.Registration.VerifyOtpAsync(new(issued.RegistrationId!.Value, f.Sender.Sent.Single().Otp));
    Check((await services.Registration.CompleteAsync(f.Completion(verified))).IsSuccess);
    var account = f.Repository.Accounts.Single();
    Check(account.Role == UserRole.Client && account.Balance == 0m && account.EmailVerified);
    Check(account.PasswordHash.Iterations == Pbkdf2PasswordHasher.MinimumAcceptedIterations);
    Check(new Pbkdf2PasswordHasher().VerifyPassword("Password!123", account.PasswordHash));
});
AddAsync("real Server config-check command validates configuration without network or secrets in output", async () =>
{
    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (string argument in new[] { "exec", "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "NetCafeManager.AuthSetupSmoke.runtimeconfig.json"),
        "--depsfile", Path.Combine(AppContext.BaseDirectory, "NetCafeManager.AuthSetupSmoke.deps.json"),
        typeof(AuthenticationService).Assembly.Location, "--check-auth-config" }) start.ArgumentList.Add(argument);
    var values = EnvironmentValues(); values["NETCAFE_REGISTRATION_ENABLED"] = "false";
    foreach (string key in new[] { "NETCAFE_SMTP_SECURITY", "NETCAFE_PBKDF2_ITERATIONS" }) start.Environment.Remove(key);
    foreach (var value in values) start.Environment[value.Key] = value.Value;
    using var process = Process.Start(start)!;
    Task<string> stdout = process.StandardOutput.ReadToEndAsync(), stderr = process.StandardError.ReadToEndAsync();
    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
    catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
    string output = await stdout + await stderr;
    Check(process.ExitCode == 0 && output.Contains("No database or SMTP connection was attempted."));
    foreach (string key in new[] { "NETCAFE_DB_CONNECTION", "NETCAFE_SMTP_PASSWORD", "NETCAFE_OTP_HASH_SECRET_BASE64" })
        Check(!output.Contains(values[key]!));
});

foreach (bool registration in new[] { false, true })
{
    AddAsync((registration ? "registration" : "recovery") + " SMTP refuses a server without STARTTLS", () => CheckSmtpTlsAsync(registration, false));
    AddAsync((registration ? "registration" : "recovery") + " SMTP refuses an untrusted TLS certificate", () => CheckSmtpTlsAsync(registration, true));
}

async Task CheckSmtpTlsAsync(bool registration, bool offersTls)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using RSA rsa = RSA.Create(2048);
    var certRequest = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var names = new SubjectAlternativeNameBuilder(); names.AddDnsName("localhost"); names.AddIpAddress(IPAddress.Loopback);
    certRequest.CertificateExtensions.Add(names.Build());
    using var certificate = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
    Task server = ServeAsync();
    try
    {
        SmtpOptions smtp = Smtp() with { Host = "127.0.0.1", Port = port };
        Exception? rejected = null;
        try
        {
            if (registration) await new MailKitRegistrationCodeSender(smtp).SendAsync("client@example.test", "123456", DateTimeOffset.UtcNow.AddMinutes(5), deadline.Token);
            else await new MailKitPasswordResetCodeSender(smtp).SendAsync("client@example.test", "123456", DateTimeOffset.UtcNow.AddMinutes(5), deadline.Token);
        }
        catch (Exception error) when (error is NotSupportedException or AuthenticationException or MailKit.Security.SslHandshakeException)
        { rejected = error; }
        Check(offersTls ? rejected is MailKit.Security.SslHandshakeException : rejected is NotSupportedException,
            "SMTP must reject unsupported/untrusted TLS with the expected failure");
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }
    finally { listener.Stop(); deadline.Cancel(); }

    async Task ServeAsync()
    {
        using TcpClient peer = await listener.AcceptTcpClientAsync(deadline.Token);
        using NetworkStream stream = peer.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, false, leaveOpen: true);
        using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" };
        await writer.WriteLineAsync("220 localhost ESMTP");
        string? hello = await reader.ReadLineAsync(deadline.Token);
        Check(hello?.StartsWith("EHLO ", StringComparison.Ordinal) == true);
        await writer.WriteLineAsync(offersTls ? "250-localhost\r\n250 STARTTLS" : "250 localhost");
        string? command = await reader.ReadLineAsync(deadline.Token);
        if (!offersTls)
        {
            Check(command is null || command == "QUIT", "No authentication or message may be sent over plaintext");
            return;
        }
        Check(command == "STARTTLS");
        await writer.WriteLineAsync("220 Begin TLS");
        using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            { ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 }, deadline.Token);
        }
        catch (Exception error) when (error is IOException or AuthenticationException) { }
    }
}

AddAsync("expired verification cannot acknowledge a remote command directly through the service", async () =>
{
    var values = EnvironmentValues(); var clock = new ManualClock();
    var service = new RemoteCommandService(values["NETCAFE_DB_CONNECTION"]!, clock);
    var machine = new VerifiedMachine(7, "PC-07", clock.GetUtcNow().AddHours(-2), clock.GetUtcNow().AddHours(-1));
    var result = await service.CompleteAsync(machine, new RemoteCommandResultRequest(Guid.NewGuid(), true, null));
    Check(!result.IsSuccess && result.ErrorCode == "COMMAND_VERIFICATION_EXPIRED");
});

int failed = 0;
foreach (var test in tests)
{
    try { await test.Run(); Console.WriteLine("PASS " + test.Name); }
    catch (Exception error) { failed++; Console.WriteLine("FAIL " + test.Name + ": " + error.GetType().Name + ": " + error.Message); }
}
Console.WriteLine($"Auth setup: {tests.Count - failed}/{tests.Count} passed");
return failed == 0 ? 0 : 1;

internal sealed class ResetSender : IPasswordResetCodeSender
{
    public Task SendAsync(string email, string otp, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("SMTP network is not used by this composition test.");
}
