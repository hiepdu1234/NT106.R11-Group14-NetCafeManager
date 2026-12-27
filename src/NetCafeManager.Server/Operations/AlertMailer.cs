using MimeKit;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Logging;
using NetCafeManager.Shared.Operations;

namespace NetCafeManager.Server.Operations;

/// <summary>
/// Mails the person in charge when something critical lasts, and once more when it is over.
/// A short interruption is not worth a mail, and a flood of them would soon be ignored.
/// </summary>
internal sealed class AlertMailer(
    Func<string, string, CancellationToken, Task> send,
    TimeProvider? timeProvider = null)
{
    internal static readonly TimeSpan LastsFor = TimeSpan.FromSeconds(50);
    internal static readonly TimeSpan BetweenAlerts = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private DateTimeOffset? _criticalSince;
    private DateTimeOffset _notBefore;
    private bool _told;

    /// <summary>Returns null when no address is configured in NETCAFE_ALERT_EMAIL.</summary>
    internal static AlertMailer? FromEnvironment(SmtpOptions smtp)
    {
        string? address = Environment.GetEnvironmentVariable("NETCAFE_ALERT_EMAIL")?.Trim();
        if (string.IsNullOrEmpty(address))
        {
            return null;
        }

        if (!MailboxAddress.TryParse(address, out MailboxAddress? to))
        {
            throw new InvalidOperationException("NETCAFE_ALERT_EMAIL phải là địa chỉ email hợp lệ.");
        }

        return new AlertMailer((subject, text, cancellationToken) =>
        {
            var message = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = text } };
            message.To.Add(to);
            return MailKitPasswordResetCodeSender.DeliverAsync(smtp, message, cancellationToken);
        });
    }

    internal async Task UpdateAsync(HealthReport report, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        bool critical = report.Level == HealthLevels.Critical;
        _criticalSince = critical ? _criticalSince ?? now : null;
        if (critical == _told || now < _notBefore || (critical && now - _criticalSince < LastsFor))
        {
            return;
        }

        try
        {
            await send(
                critical ? "NetCafeManager: máy chủ có lỗi nghiêm trọng" : "NetCafeManager: máy chủ đã hết lỗi nghiêm trọng",
                Describe(report),
                cancellationToken);
            _told = critical;
            // The news that it is over may follow at any time.
            _notBefore = critical ? now : now + BetweenAlerts;
            ServerLog.Info("ALERT_MAIL_SENT", "Da gui email canh bao suc khoe Server.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _notBefore = now + RetryAfterFailure;
            ServerLog.Error("ALERT_MAIL_FAILED", $"Khong gui duoc email canh bao: {ex.GetType().Name}", ex);
        }
    }

    private static string Describe(HealthReport report)
    {
        IEnumerable<string> lines = report.Items
            .Where(item => item.Level != HealthLevels.Good)
            .Select(item => $"- {item.Name}: {item.Message}")
            .DefaultIfEmpty("Mọi mục kiểm tra đều bình thường.");
        return $"Lúc {report.CheckedAt.ToLocalTime():HH:mm dd/MM/yyyy}:\n{string.Join('\n', lines)}\n\n" +
               "Xem chi tiết ở tab Sức khỏe Server trong phần mềm quản trị.";
    }
}
