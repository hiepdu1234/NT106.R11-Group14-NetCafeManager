using NetCafeManager.Server.Networking;

namespace NetCafeManager.Server.Authentication;

/// <summary>
/// Failed logins per source address and per account at one address. One address that keeps
/// guessing blocks itself, not the owner of the account at another machine. The limit per
/// account over all addresses is in <see cref="LoginAttemptLimiter"/>.
/// </summary>
public sealed class LoginThrottle
{
    public const int FailuresPerAccountAndAddress = 5;
    public const int FailuresPerAddress = 20;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly WindowCounter _perAddress;
    private readonly WindowCounter _perAccountAndAddress;

    public LoginThrottle(TimeProvider? timeProvider = null)
    {
        _perAddress = new WindowCounter(FailuresPerAddress, Window, timeProvider);
        _perAccountAndAddress = new WindowCounter(FailuresPerAccountAndAddress, Window, timeProvider);
    }

    public TimeSpan? BlockedFor(string address) => _perAddress.BlockedFor(address);

    public TimeSpan? BlockedFor(string identity, string address) =>
        _perAccountAndAddress.BlockedFor(Key(identity, address));

    /// <summary>
    /// Returns how many times in a row the account failed at this address. At
    /// <see cref="FailuresPerAccountAndAddress"/> it is blocked there.
    /// </summary>
    public int RecordFailure(string identity, string address)
    {
        string key = Key(identity, address);
        _perAddress.TryAdd(address);
        _perAccountAndAddress.TryAdd(key);
        return _perAccountAndAddress.CountOf(key);
    }

    /// <summary>Wait before answering a wrong password: 0, 0.25, 0.5, 1 and 2 seconds.</summary>
    public static TimeSpan DelayAfter(int failures) =>
        failures <= 1
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(Math.Min(2, 0.25 * Math.Pow(2, failures - 2)));

    // Only the pair: a guesser who also has a valid account must not clear the address.
    public void RecordSuccess(string identity, string address) =>
        _perAccountAndAddress.Reset(Key(identity, address));

    private static string Key(string identity, string address) => $"{address}|{identity}";
}
