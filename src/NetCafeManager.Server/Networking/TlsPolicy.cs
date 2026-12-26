using System.Security.Authentication;

namespace NetCafeManager.Server.Networking;

/// <summary>The two TLS profiles of the server, chosen with NETCAFE_TLS_PROFILE.</summary>
public static class TlsPolicy
{
    /// <summary>
    /// What Windows itself allows, but never below TLS 1.2 (<see cref="IsAccepted"/>). The
    /// default, for rooms that still have Windows 10.
    /// </summary>
    public const string Compatible = "Compatible";

    /// <summary>TLS 1.3 only. Every machine needs Windows 11 or Windows Server 2022.</summary>
    public const string Strict13 = "Strict13";

    public static SslProtocols Parse(string? profile)
    {
        string name = profile?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Equals(Compatible, StringComparison.OrdinalIgnoreCase))
        {
            return SslProtocols.None;
        }

        return name.Equals(Strict13, StringComparison.OrdinalIgnoreCase)
            ? SslProtocols.Tls13
            : throw new InvalidOperationException(
                $"NETCAFE_TLS_PROFILE phải là {Compatible} hoặc {Strict13}.");
    }

    /// <summary>Checked after the handshake, in case Windows still has an old version enabled.</summary>
    public static bool IsAccepted(SslProtocols negotiated) =>
        negotiated is SslProtocols.Tls12 or SslProtocols.Tls13;

    public static string Describe(SslProtocols protocols) =>
        protocols == SslProtocols.Tls13
            ? "Strict13, chỉ TLS 1.3"
            : "Compatible, theo Windows và không dưới TLS 1.2";
}
