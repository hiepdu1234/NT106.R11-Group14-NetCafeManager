using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Operations;

namespace NetCafeManager.Server.Operations;

/// <summary>What the network layer did in the last minutes, in a fixed amount of memory.</summary>
internal sealed class ServerMetrics
{
    internal const int WindowMinutes = 5;

    private struct Minute
    {
        internal long Number;
        internal int Requests;
        internal double Total;
        internal double Slowest;
    }

    private readonly TimeProvider _clock;
    private readonly DateTimeOffset _startedAt;
    private readonly Minute[] _minutes = new Minute[WindowMinutes];
    private readonly object _sync = new();
    private int _connections;

    internal ServerMetrics(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _startedAt = _clock.GetUtcNow();
    }

    internal void ConnectionOpened() => Interlocked.Increment(ref _connections);

    internal void ConnectionClosed() => Interlocked.Decrement(ref _connections);

    internal void RequestServed(TimeSpan elapsed)
    {
        long number = CurrentMinute();
        lock (_sync)
        {
            ref Minute minute = ref _minutes[number % WindowMinutes];
            if (minute.Number != number)
            {
                minute = new Minute { Number = number };
            }

            minute.Requests++;
            minute.Total += elapsed.TotalMilliseconds;
            minute.Slowest = Math.Max(minute.Slowest, elapsed.TotalMilliseconds);
        }
    }

    internal ServerActivity Snapshot(int connectedMachines)
    {
        long oldest = CurrentMinute() - WindowMinutes + 1;
        int requests = 0;
        double total = 0, slowest = 0;
        lock (_sync)
        {
            foreach (Minute minute in _minutes)
            {
                if (minute.Number >= oldest)
                {
                    requests += minute.Requests;
                    total += minute.Total;
                    slowest = Math.Max(slowest, minute.Slowest);
                }
            }
        }

        return new ServerActivity(
            ProtocolVersions.OfProgram(typeof(ServerMetrics).Assembly),
            _startedAt,
            Volatile.Read(ref _connections),
            connectedMachines,
            requests,
            requests == 0 ? 0 : total / requests,
            slowest,
            WindowMinutes);
    }

    private long CurrentMinute() => _clock.GetUtcNow().ToUnixTimeSeconds() / 60;
}
