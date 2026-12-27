using System.Net.Mail;

namespace NetCafeManager.Server.Authentication;

public static class SmtpOptionsValidator
{
    public static void ValidateForOtp(SmtpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Host) || options.Host.Length > 253 ||
            options.Host.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            options.Host.Contains('/') || options.Host.Contains('\\'))
            throw new ArgumentException("SMTP host must be a host name or IP address.", nameof(options));
        if (options.Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), "SMTP port must be between 1 and 65535.");
        if (options.SecurityMode is not (SmtpSecurityMode.StartTls or SmtpSecurityMode.SslOnConnect))
            throw new ArgumentException("OTP SMTP requires StartTls or SslOnConnect.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.FromEmail) || options.FromEmail.Any(char.IsControl) ||
            !MailAddress.TryCreate(options.FromEmail, out MailAddress? address) ||
            !string.Equals(address.Address, options.FromEmail, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("SMTP from address must be one valid email address.", nameof(options));
        if (options.FromName is null || options.FromName.Any(char.IsControl))
            throw new ArgumentException("SMTP from name contains invalid characters.", nameof(options));
        if (options.Username is null || options.Password is null || options.Username.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(options.Username) != string.IsNullOrEmpty(options.Password))
            throw new ArgumentException("SMTP username and password must both be supplied, or both omitted.", nameof(options));
    }
}
