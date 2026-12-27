namespace NetCafeManager.Server.Authentication;

/// <summary>
/// Host-lifetime, bounded protection for one Server process. Use account IDs for
/// existing accounts, so aliases accepted by the database share the same budget.
/// Restarting the process clears this state; distributed persistence is a later adapter.
/// </summary>
public sealed class LoginAttemptLimiter
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _clock;
    private readonly int _maximumFailures;
    private readonly int _capacity;
    private readonly TimeSpan _window;
    private readonly TimeSpan _lockout;
    private DateTimeOffset _nextCleanup;

    public LoginAttemptLimiter(
        TimeProvider? timeProvider = null,
        int maximumFailures = 5,
        TimeSpan? failureWindow = null,
        TimeSpan? lockoutDuration = null,
        int maximumTrackedIdentities = 10_000)
    {
        _clock = timeProvider ?? TimeProvider.System;
        _maximumFailures = maximumFailures;
        _capacity = maximumTrackedIdentities;
        _window = failureWindow ?? TimeSpan.FromMinutes(5);
        _lockout = lockoutDuration ?? TimeSpan.FromMinutes(5);
        if (_maximumFailures <= 0) throw new ArgumentOutOfRangeException(nameof(maximumFailures));
        if (_capacity <= 0) throw new ArgumentOutOfRangeException(nameof(maximumTrackedIdentities));
        if (_window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(failureWindow));
        if (_lockout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lockoutDuration));
    }

    // One password verification in flight per identity. Rejected requests do
    // not extend a lockout, and cannot run additional expensive password hashes.
    public Attempt? TryBegin(string identity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        if (identity.Length > 256) throw new ArgumentOutOfRangeException(nameof(identity));
        lock (_sync)
        {
            DateTimeOffset now = _clock.GetUtcNow();
            if (now >= _nextCleanup)
            {
                foreach (string key in _entries.Where(pair => !pair.Value.InFlight &&
                    pair.Value.WindowEndsAt <= now && pair.Value.LockedUntil <= now)
                    .Select(pair => pair.Key).ToArray())
                    _entries.Remove(key);
                _nextCleanup = now.AddMinutes(1);
            }

            if (!_entries.TryGetValue(identity, out Entry? entry))
            {
                // Fail closed instead of evicting a locked or in-flight identity.
                if (_entries.Count >= _capacity) return null;
                entry = new Entry { WindowEndsAt = now + _window };
                _entries.Add(identity, entry);
            }
            if (entry.InFlight || entry.LockedUntil > now) return null;
            if (entry.WindowEndsAt <= now || entry.Failures >= _maximumFailures)
            {
                entry.Failures = 0;
                entry.WindowEndsAt = now + _window;
            }
            entry.InFlight = true;
            return new Attempt(this, identity);
        }
    }

    private void Finish(string identity, bool? succeeded)
    {
        lock (_sync)
        {
            Entry entry = _entries[identity];
            entry.InFlight = false;
            if (succeeded == true)
            {
                _entries.Remove(identity);
                return;
            }
            if (succeeded == false)
            {
                DateTimeOffset now = _clock.GetUtcNow();
                if (entry.WindowEndsAt <= now)
                {
                    entry.Failures = 0;
                    entry.WindowEndsAt = now + _window;
                }
                if (++entry.Failures >= _maximumFailures)
                    entry.LockedUntil = now + _lockout;
            }
        }
    }

    private sealed class Entry
    {
        public int Failures;
        public bool InFlight;
        public DateTimeOffset WindowEndsAt;
        public DateTimeOffset LockedUntil;
    }

    public sealed class Attempt : IDisposable
    {
        private LoginAttemptLimiter? _owner;
        private readonly string _identity;
        internal Attempt(LoginAttemptLimiter owner, string identity)
        {
            _owner = owner;
            _identity = identity;
        }
        public void RecordSuccess() => Complete(true);
        public void RecordFailure() => Complete(false);
        // Cancellation/storage failures release the reservation without counting
        // a wrong password. All completion paths are idempotent.
        public void Dispose() => Complete(null);
        private void Complete(bool? succeeded) =>
            Interlocked.Exchange(ref _owner, null)?.Finish(_identity, succeeded);
    }
}
