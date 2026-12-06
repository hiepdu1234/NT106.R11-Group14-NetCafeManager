
using NetCafeManager.Shared.Administration;

namespace NetCafeManager.Shared.Sessions;

public static class RemoteCommandPollDefaults
{
    public static readonly TimeSpan Interval =
        TimeSpan.FromSeconds(2);
}

public sealed record RemoteCommandPollRequest(
    DateTimeOffset SentAt);

public sealed record RemoteCommandPollResponse(
    PendingRemoteCommand? PendingCommand,
    string? ComputerStatus);
