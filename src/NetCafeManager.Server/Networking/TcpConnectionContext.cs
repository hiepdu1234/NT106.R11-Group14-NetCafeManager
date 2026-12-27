using System.Collections.Frozen;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Authentication.TwoFactor;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Networking;

public sealed class TcpConnectionContext
{
    private long _lastHeartbeatUtcTicks;
    private int _heartbeatTimedOut;
    private AccessRevocation? _revocation;

    public VerifiedMachine? VerifiedMachine { get; internal set; }

    /// <summary>Set by the server when it accepts the connection.</summary>
    public string? RemoteIpAddress { get; internal set; }

    /// <summary>Why the login was taken away, until the client knows or logs in again.</summary>
    public string? RevocationNotice { get; internal set; }

    public DateTimeOffset? LastHeartbeatReceivedAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastHeartbeatUtcTicks);
            return ticks == 0
                ? null
                : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    public bool HeartbeatTimedOut
    {
        get => Volatile.Read(ref _heartbeatTimedOut) == 1;
        internal set => Volatile.Write(
            ref _heartbeatTimedOut,
            value ? 1 : 0);
    }

    public AuthenticatedUser? User { get; internal set; }

    public string? SessionToken { get; internal set; }

    public UsageSessionSummary? ActiveUsageSession { get; internal set; }

    /// <summary>Null until the client has greeted; then every message must carry it.</summary>
    public int? ProtocolVersion { get; internal set; }

    /// <summary>What the client says its program is. Only shown, never trusted.</summary>
    public string? ProgramVersion { get; internal set; }

    /// <summary>The names from ProtocolCapabilities the client told.</summary>
    internal FrozenSet<string> Capabilities { get; set; } = FrozenSet<string>.Empty;

    /// <summary>An administrator who has shown the password but not the second factor.</summary>
    internal PendingLogin? PendingLogin { get; set; }

    /// <summary>Until then dangerous commands do not ask again who is at the keyboard.</summary>
    internal DateTimeOffset? SteppedUpUntil { get; set; }

    internal PendingTwoFactorSetup? TwoFactorSetup { get; set; }

    internal void SetVerifiedMachine(
        VerifiedMachine machine,
        DateTimeOffset verifiedAt)
    {
        VerifiedMachine = machine;
        Interlocked.Exchange(
            ref _lastHeartbeatUtcTicks,
            verifiedAt.UtcDateTime.Ticks);
        HeartbeatTimedOut = false;
    }

    internal void MarkHeartbeat(DateTimeOffset receivedAt)
    {
        Interlocked.Exchange(
            ref _lastHeartbeatUtcTicks,
            receivedAt.UtcDateTime.Ticks);
        HeartbeatTimedOut = false;
    }

    /// <summary>
    /// Called from another connection. Only the own loop of this connection changes its login,
    /// so the request is left here until that loop picks it up.
    /// </summary>
    internal void RevokeAccess(AccessRevocation revocation) =>
        Volatile.Write(ref _revocation, revocation);

    internal AccessRevocation? TakeRevocation() =>
        Interlocked.Exchange(ref _revocation, null);

    internal SessionBalanceStatus? DescribeRevocation() =>
        RevocationNotice is { } message
            ? new SessionBalanceStatus(
                HasActiveSession: false,
                ShouldWarn: false,
                SessionEnded: true,
                RemainingBalance: 0m,
                EstimatedRemaining: TimeSpan.Zero,
                message)
            : null;

    internal void ClearAuthentication()
    {
        User = null;
        SessionToken = null;
        ActiveUsageSession = null;
        PendingLogin = null;
        SteppedUpUntil = null;
        TwoFactorSetup = null;
    }
}
