using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using NetCafeManager.Infrastructure.Security;

namespace NetCafeManager.Server.Authentication;

/// <summary>Validated host configuration; never print credentials or secret values.</summary>
public sealed class ServerAuthenticationConfiguration : IDisposable
{
    private readonly object _sync = new();
    private byte[]? _otpSecret;
    public string ConnectionString { get; }
    public SmtpOptions Smtp { get; }
    public int PasswordHashIterations { get; }
    public bool RegistrationEnabled { get; }

    private ServerAuthenticationConfiguration(string connectionString, SmtpOptions smtp,
        int iterations, bool registrationEnabled, byte[] secret)
    {
        ConnectionString = connectionString;
        Smtp = smtp;
        PasswordHashIterations = iterations;
        RegistrationEnabled = registrationEnabled;
        _otpSecret = secret;
    }

    public static ServerAuthenticationConfiguration Load(Func<string, string?>? readEnvironment = null)
    {
        Func<string, string?> read = readEnvironment ?? Environment.GetEnvironmentVariable;
        string Required(string name) => read(name) is { } value && !string.IsNullOrWhiteSpace(value)
            ? value : throw new InvalidOperationException("Missing environment variable " + name + ".");

        string connectionString = Required("NETCAFE_DB_CONNECTION");
        try
        {
            var sql = new SqlConnectionStringBuilder(connectionString);
            if (string.IsNullOrWhiteSpace(sql.DataSource) || string.IsNullOrWhiteSpace(sql.InitialCatalog))
                throw new ArgumentException();
        }
        catch (ArgumentException)
        {
            // Do not retain an inner exception that may contain connection input.
            throw new InvalidOperationException("NETCAFE_DB_CONNECTION must identify a SQL Server and database.");
        }

        int ReadInteger(string name, int min, int max, int? fallback = null)
        {
            string? raw = read(name);
            if (string.IsNullOrWhiteSpace(raw) && fallback is { } defaultValue) return defaultValue;
            if (!int.TryParse(raw, out int value) || value < min || value > max)
                throw new InvalidOperationException($"{name} must be between {min} and {max}.");
            return value;
        }

        string security = read("NETCAFE_SMTP_SECURITY") ?? nameof(SmtpSecurityMode.StartTls);
        if (!Enum.TryParse(security, true, out SmtpSecurityMode mode) ||
            mode is not (SmtpSecurityMode.StartTls or SmtpSecurityMode.SslOnConnect))
            throw new InvalidOperationException("NETCAFE_SMTP_SECURITY must be StartTls or SslOnConnect.");
        var smtp = new SmtpOptions(Required("NETCAFE_SMTP_HOST").Trim(),
            ReadInteger("NETCAFE_SMTP_PORT", 1, 65535), mode,
            read("NETCAFE_SMTP_USERNAME")?.Trim() ?? string.Empty,
            read("NETCAFE_SMTP_PASSWORD") ?? string.Empty,
            Required("NETCAFE_SMTP_FROM").Trim(), read("NETCAFE_SMTP_FROM_NAME") ?? "NetCafeManager");
        SmtpOptionsValidator.ValidateForOtp(smtp);

        int iterations = ReadInteger("NETCAFE_PBKDF2_ITERATIONS",
            Pbkdf2PasswordHasher.MinimumAcceptedIterations, Pbkdf2PasswordHasher.MaximumAcceptedIterations,
            Pbkdf2PasswordHasher.DefaultIterations);
        bool enabled = false;
        string? enabledText = read("NETCAFE_REGISTRATION_ENABLED");
        if (enabledText is not null && !bool.TryParse(enabledText, out enabled))
            throw new InvalidOperationException("NETCAFE_REGISTRATION_ENABLED must be true or false.");

        byte[] secret;
        try { secret = Convert.FromBase64String(Required("NETCAFE_OTP_HASH_SECRET_BASE64")); }
        catch (FormatException)
        {
            throw new InvalidOperationException("NETCAFE_OTP_HASH_SECRET_BASE64 must be valid Base64.");
        }
        if (secret.Length < 32)
        {
            CryptographicOperations.ZeroMemory(secret);
            throw new InvalidOperationException("NETCAFE_OTP_HASH_SECRET_BASE64 requires at least 32 random bytes.");
        }
        return new ServerAuthenticationConfiguration(connectionString, smtp, iterations, enabled, secret);
    }

    internal byte[] CopyOtpHashSecret()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_otpSecret is null, this);
            return (byte[])_otpSecret.Clone();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_otpSecret is null) return;
            CryptographicOperations.ZeroMemory(_otpSecret);
            _otpSecret = null;
        }
    }

    public override string ToString() =>
        $"ServerAuthenticationConfiguration {{ RegistrationEnabled = {RegistrationEnabled}, Credentials = [REDACTED] }}";
}
