using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace NetCafeManager.Server.Authentication;

public sealed class SessionManager
{
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(8);

    private readonly ConcurrentDictionary<string, UserSession> _sessions =
        new(StringComparer.Ordinal);

    // Orders "create a token" against "revoke all tokens of the account".
    private readonly object _sync = new();
    private readonly Dictionary<Guid, long> _lastRevocation = [];
    private long _revocations;

    /// <summary>
    /// Take it before reading the account. A login that started before a revocation and
    /// finishes after it checked the old state and must not get a token.
    /// </summary>
    public long RevocationMark
    {
        get { lock (_sync) return _revocations; }
    }

    public UserSession? TryCreate(UserAccount account, DateTimeOffset now, long revocationMark)
    {
        ArgumentNullException.ThrowIfNull(account);
        lock (_sync)
        {
            return _lastRevocation.GetValueOrDefault(account.Id) > revocationMark
                ? null
                : Create(account, now);
        }
    }

    public UserSession Create(UserAccount account, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(account);

        while (true)
        {
            string token = CreateSecureToken();
            UserSession session = new(
                token,
                account.Id,
                account.Username,
                account.Role,
                now,
                now.Add(DefaultLifetime));

            if (_sessions.TryAdd(token, session))
            {
                return session;
            }
        }
    }

    public bool TryValidate(string token, DateTimeOffset now, out UserSession? session)
    {
        session = null;

        if (string.IsNullOrWhiteSpace(token) ||
            !_sessions.TryGetValue(token, out UserSession? storedSession))
        {
            return false;
        }

        if (storedSession.ExpiresAt <= now)
        {
            _sessions.TryRemove(token, out _);
            return false;
        }

        session = storedSession;
        return true;
    }

    public bool Revoke(string token) =>
        !string.IsNullOrWhiteSpace(token) && _sessions.TryRemove(token, out _);

    public int RevokeAllForUser(Guid userId)
    {
        lock (_sync)
        {
            _lastRevocation[userId] = ++_revocations;
            int revokedCount = 0;
            foreach ((string token, UserSession session) in _sessions)
            {
                if (session.UserId == userId && _sessions.TryRemove(token, out _))
                {
                    revokedCount++;
                }
            }

            return revokedCount;
        }
    }

    private static string CreateSecureToken()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
