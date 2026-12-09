using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Networking;

// Connection health is separate from business status (in use/locked/maintenance)
// and from any future cloud synchronization state.
public enum HeartbeatConnectionHealth { Unknown, Healthy, AwaitingHeartbeat, Disconnected }

public static class HeartbeatTimeoutPolicy
{
    public static HeartbeatConnectionHealth GetHealth(
        DateTimeOffset? lastHeartbeat, DateTimeOffset now)
    {
        if (lastHeartbeat is null) return HeartbeatConnectionHealth.Unknown;
        if (IsTimedOut(lastHeartbeat, now, HeartbeatDefaults.EffectiveTimeout))
            return HeartbeatConnectionHealth.Disconnected;
        return now - lastHeartbeat.Value > HeartbeatDefaults.SuspectAfter
            ? HeartbeatConnectionHealth.AwaitingHeartbeat
            : HeartbeatConnectionHealth.Healthy;
    }

    public static bool IsTimedOut(
        DateTimeOffset? lastHeartbeat,
        DateTimeOffset now,
        TimeSpan timeout)
    {
        if (lastHeartbeat is null)
        {
            return false;
        }

        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        return now - lastHeartbeat.Value > timeout;
    }
}
