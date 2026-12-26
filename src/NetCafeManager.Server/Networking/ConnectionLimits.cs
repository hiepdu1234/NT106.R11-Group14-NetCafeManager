using System.Globalization;

namespace NetCafeManager.Server.Networking;

/// <summary>How many connections the server keeps and how long an unproven one may live.</summary>
public sealed record ConnectionLimits
{
    public int MaxConnections { get; init; } = 500;

    public int MaxConnectionsPerIp { get; init; } = 100;

    public TimeSpan TlsHandshake { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Longest silence of a connection that has not proved its machine key.</summary>
    public TimeSpan UnverifiedIdle { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Longest life of such a connection even when it keeps talking. The client allows itself
    /// 45 seconds to connect and prove its key. A request being processed is never cut.
    /// </summary>
    public TimeSpan UnverifiedTotal { get; init; } = TimeSpan.FromSeconds(60);

    public static ConnectionLimits FromEnvironment()
    {
        var defaults = new ConnectionLimits();
        return new ConnectionLimits
        {
            MaxConnections = Read("NETCAFE_MAX_CONNECTIONS", defaults.MaxConnections, 1, 10_000),
            MaxConnectionsPerIp = Read("NETCAFE_MAX_CONNECTIONS_PER_IP", defaults.MaxConnectionsPerIp, 1, 10_000),
            TlsHandshake = ReadSeconds("NETCAFE_TLS_HANDSHAKE_SECONDS", defaults.TlsHandshake),
            UnverifiedIdle = ReadSeconds("NETCAFE_UNVERIFIED_IDLE_SECONDS", defaults.UnverifiedIdle),
            UnverifiedTotal = ReadSeconds("NETCAFE_UNVERIFIED_TOTAL_SECONDS", defaults.UnverifiedTotal)
        };
    }

    private static TimeSpan ReadSeconds(string name, TimeSpan fallback) =>
        TimeSpan.FromSeconds(Read(name, (int)fallback.TotalSeconds, 1, 600));

    private static int Read(string name, int fallback, int minimum, int maximum)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int value) &&
               value >= minimum && value <= maximum
            ? value
            : throw new InvalidOperationException($"{name} phải nằm trong khoảng {minimum}-{maximum}.");
    }
}

/// <summary>Counts open connections, in total and per address.</summary>
internal sealed class ConnectionAdmission(ConnectionLimits limits)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, int> _perAddress = new(StringComparer.Ordinal);
    private int _total;

    internal bool TryEnter(string address)
    {
        lock (_sync)
        {
            int current = _perAddress.GetValueOrDefault(address);
            if (_total >= limits.MaxConnections || current >= limits.MaxConnectionsPerIp)
            {
                return false;
            }

            _perAddress[address] = current + 1;
            _total++;
            return true;
        }
    }

    internal void Leave(string address)
    {
        lock (_sync)
        {
            _total--;
            if (_perAddress[address] == 1)
            {
                _perAddress.Remove(address);
            }
            else
            {
                _perAddress[address]--;
            }
        }
    }
}
