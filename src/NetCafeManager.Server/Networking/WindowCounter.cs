namespace NetCafeManager.Server.Networking;

/// <summary>
/// Counts events per key inside a fixed window that starts with the first event. Memory is
/// bounded: when the table is full of live keys, new keys are refused instead of evicting one.
/// </summary>
public sealed class WindowCounter
{
    private sealed class Entry
    {
        internal int Count;
        internal DateTimeOffset EndsAt;
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _clock;
    private readonly int _limit;
    private readonly TimeSpan _window;
    private readonly int _capacity;
    private DateTimeOffset _nextCleanup;

    public WindowCounter(
        int limit,
        TimeSpan window,
        TimeProvider? timeProvider = null,
        int maximumKeys = 10_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumKeys);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        _limit = limit;
        _window = window;
        _clock = timeProvider ?? TimeProvider.System;
        _capacity = maximumKeys;
    }

    /// <summary>Counts one event. False when the key is already at its limit.</summary>
    public bool TryAdd(string key)
    {
        lock (_sync)
        {
            DateTimeOffset now = _clock.GetUtcNow();
            RemoveExpired(now);
            if (!_entries.TryGetValue(key, out Entry? entry))
            {
                if (_entries.Count >= _capacity)
                {
                    return false;
                }

                entry = new Entry { EndsAt = now + _window };
                _entries.Add(key, entry);
            }
            else if (entry.EndsAt <= now)
            {
                entry.Count = 0;
                entry.EndsAt = now + _window;
            }

            if (entry.Count >= _limit)
            {
                return false;
            }

            entry.Count++;
            return true;
        }
    }

    /// <summary>Events of the key inside its current window.</summary>
    public int CountOf(string key)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(key, out Entry? entry) && entry.EndsAt > _clock.GetUtcNow()
                ? entry.Count
                : 0;
        }
    }

    /// <summary>How long the key stays blocked, or null when it is below its limit.</summary>
    public TimeSpan? BlockedFor(string key)
    {
        lock (_sync)
        {
            DateTimeOffset now = _clock.GetUtcNow();
            return _entries.TryGetValue(key, out Entry? entry) &&
                   entry.EndsAt > now &&
                   entry.Count >= _limit
                ? entry.EndsAt - now
                : null;
        }
    }

    public void Reset(string key)
    {
        lock (_sync)
        {
            _entries.Remove(key);
        }
    }

    private void RemoveExpired(DateTimeOffset now)
    {
        if (now < _nextCleanup)
        {
            return;
        }

        foreach (string key in _entries
                     .Where(pair => pair.Value.EndsAt <= now)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _entries.Remove(key);
        }

        _nextCleanup = now.AddMinutes(1);
    }
}
