namespace NetCafeManager.Server.Authentication.Registration;

/// <summary>One host-lifetime instance shared by every registration connection.</summary>
public sealed class RegistrationSourceRateLimiter
{
    private readonly object _sync = new();
    private readonly Dictionary<int, Budget> _budgets = [];
    private readonly TimeProvider _clock;
    private DateTimeOffset _nextCleanup;
    public RegistrationSourceRateLimiter(TimeProvider? timeProvider = null) =>
        _clock = timeProvider ?? TimeProvider.System;

    // Machine ID is supplied by the verified connection, never by client JSON.
    // Limit email requests even if usernames/emails/challenge IDs keep changing.
    public bool TryAcquire(int verifiedComputerId, bool requestsEmail)
    {
        if (verifiedComputerId <= 0) return false;
        lock (_sync)
        {
            DateTimeOffset now = _clock.GetUtcNow();
            if (now >= _nextCleanup)
            {
                foreach (int key in _budgets.Where(x => x.Value.EndsAt <= now)
                    .Select(x => x.Key).ToArray()) _budgets.Remove(key);
                _nextCleanup = now.AddMinutes(1);
            }
            if (!_budgets.TryGetValue(verifiedComputerId, out Budget? budget) || budget.EndsAt <= now)
            {
                if (budget is null && _budgets.Count >= 10_000) return false;
                budget = new Budget { EndsAt = now.AddMinutes(1) };
                _budgets[verifiedComputerId] = budget;
            }
            if (budget.Requests >= 30 || (requestsEmail && budget.EmailRequests >= 3)) return false;
            budget.Requests++;
            if (requestsEmail) budget.EmailRequests++;
            return true;
        }
    }

    private sealed class Budget
    {
        public DateTimeOffset EndsAt;
        public int Requests;
        public int EmailRequests;
    }
}
