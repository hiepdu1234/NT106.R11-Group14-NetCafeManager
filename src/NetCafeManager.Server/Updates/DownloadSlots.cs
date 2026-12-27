namespace NetCafeManager.Server.Updates;

/// <summary>
/// Lets only a few machines download at the same time. Twenty at once would fill the network
/// that the customers are using, and would all fail together if the package were bad.
/// </summary>
internal sealed class DownloadSlots(int count, TimeProvider clock)
{
    // A machine that was switched off half way must give its place back.
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(15);

    private readonly Dictionary<int, long> _lastUse = [];

    internal bool TryUse(int computerId)
    {
        lock (_lastUse)
        {
            foreach (int silent in _lastUse.Where(slot => clock.GetElapsedTime(slot.Value) > Silence).Select(slot => slot.Key).ToArray())
            {
                _lastUse.Remove(silent);
            }

            if (_lastUse.Count >= count && !_lastUse.ContainsKey(computerId))
            {
                return false;
            }

            _lastUse[computerId] = clock.GetTimestamp();
            return true;
        }
    }

    internal void Leave(int computerId)
    {
        lock (_lastUse)
        {
            _lastUse.Remove(computerId);
        }
    }
}
