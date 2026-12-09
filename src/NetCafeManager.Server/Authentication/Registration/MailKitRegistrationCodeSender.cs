using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace NetCafeManager.Server.Authentication.Registration;

public sealed class MailKitRegistrationCodeSender : IRegistrationCodeSender
{
    private readonly SmtpOptions _options;

    public MailKitRegistrationCodeSender(SmtpOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.FromEmail);
        if (options.Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options));
        // Registration email must not silently downgrade to plaintext SMTP.
        if (options.SecurityMode is not (SmtpSecurityMode.StartTls or SmtpSecurityMode.SslOnConnect))
            throw new ArgumentException("Registration SMTP requires StartTls or SslOnConnect.", nameof(options));
    }

    public async Task SendAsync(
        string email, string otp, DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        if (otp is not { Length: 6 } || !otp.All(char.IsAsciiDigit))
            throw new ArgumentException("Invalid OTP format.", nameof(otp));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(_options.FromName, _options.FromEmail));
        message.To.Add(MailboxAddress.Parse(email));
        message.Subject = "Xác minh đăng ký tài khoản NetCafeManager";
        message.Body = new TextPart("plain")
        {
            Text = $"Mã xác nhận đăng ký của bạn: {otp}\n" +
                $"Mã hết hạn lúc {expiresAtUtc.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.\n\n" +
                "Không chia sẻ mã này. Nếu không yêu cầu đăng ký, hãy bỏ qua email."
        };
        using var client = new SmtpClient { Timeout = 30_000 };
        await client.ConnectAsync(_options.Host, _options.Port,
            _options.SecurityMode == SmtpSecurityMode.StartTls
                ? SecureSocketOptions.StartTls : SecureSocketOptions.SslOnConnect, deadline.Token);
        if (!string.IsNullOrWhiteSpace(_options.Username))
            await client.AuthenticateAsync(_options.Username, _options.Password, deadline.Token);
        await client.SendAsync(message, deadline.Token);
        await client.DisconnectAsync(true, deadline.Token);
    }
}

