using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace NetCafeManager.Server.Authentication;

public sealed class MailKitPasswordResetCodeSender : IPasswordResetCodeSender
{
    private readonly SmtpOptions _options;

    public MailKitPasswordResetCodeSender(SmtpOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        SmtpOptionsValidator.ValidateForOtp(options);
    }

    public async Task SendAsync(
        string email,
        string otp,
        DateTimeOffset expiresAt,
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
        message.Subject = "Mã xác nhận đặt lại mật khẩu NetCafeManager";
        message.Body = new TextPart("plain")
        {
            Text = $"Mã xác nhận của bạn là: {otp}\n"
                + $"Mã có hiệu lực đến {expiresAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.\n\n"
                + "Nếu bạn không yêu cầu đặt lại mật khẩu, hãy bỏ qua email này."
        };

        using var client = new SmtpClient { Timeout = 30_000 };
        await client.ConnectAsync(
            _options.Host,
            _options.Port,
            ToSecureSocketOptions(_options.SecurityMode),
            deadline.Token);

        if (!string.IsNullOrWhiteSpace(_options.Username))
        {
            await client.AuthenticateAsync(
                _options.Username,
                _options.Password,
                deadline.Token);
        }

        await client.SendAsync(message, deadline.Token);
        await client.DisconnectAsync(true, deadline.Token);
    }

    private static SecureSocketOptions ToSecureSocketOptions(SmtpSecurityMode mode) => mode switch
    {
        SmtpSecurityMode.StartTls => SecureSocketOptions.StartTls,
        SmtpSecurityMode.SslOnConnect => SecureSocketOptions.SslOnConnect,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}
