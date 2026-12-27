using NetCafeManager.Shared.Administration;

namespace NetCafeManager.Shared.Sessions;

public static class RemoteCommandPollDefaults
{
    public static readonly TimeSpan Interval =
        TimeSpan.FromSeconds(2);

    /// <summary>A command that has no result after this time is never given to the machine again.</summary>
    public static readonly TimeSpan CommandLifetime =
        TimeSpan.FromMinutes(2);

    /// <summary>Error code of an expired command (the column holds ten characters).</summary>
    public const string ExpiredErrorCode = "HET_HAN";
}

public sealed record RemoteCommandPollRequest(
    DateTimeOffset SentAt);

/// <param name="SessionStatus">
/// Set when the server took the login away, so that the client does not wait for a heartbeat.
/// </param>
public sealed record RemoteCommandPollResponse(
    PendingRemoteCommand? PendingCommand,
    string? ComputerStatus,
    string? MaintenanceReason = null,
    SessionBalanceStatus? SessionStatus = null);
