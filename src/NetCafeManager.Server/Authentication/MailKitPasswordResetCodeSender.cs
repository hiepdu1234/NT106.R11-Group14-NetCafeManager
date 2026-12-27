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

        var message = new MimeMessage();
        message.To.Add(MailboxAddress.Parse(email));
        message.Subject = "Mã xác nhận đặt lại mật khẩu NetCafeManager";
        message.Body = new TextPart("plain")
        {
            Text = $"Mã xác nhận của bạn là: {otp}\n"
                + $"Mã có hiệu lực đến {expiresAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.\n\n"
                + "Nếu bạn không yêu cầu đặt lại mật khẩu, hãy bỏ qua email này."
        };

        await DeliverAsync(_options, message, cancellationToken);
    }

    /// <summary>Fills in the sender and hands the message to the configured mail server.</summary>
    internal static async Task DeliverAsync(
        SmtpOptions options,
        MimeMessage message,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        message.From.Add(new MailboxAddress(options.FromName, options.FromEmail));

        using var client = new SmtpClient { Timeout = 30_000 };
        await client.ConnectAsync(
            options.Host,
            options.Port,
            ToSecureSocketOptions(options.SecurityMode),
            deadline.Token);

        if (!string.IsNullOrWhiteSpace(options.Username))
        {
            await client.AuthenticateAsync(
                options.Username,
                options.Password,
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
