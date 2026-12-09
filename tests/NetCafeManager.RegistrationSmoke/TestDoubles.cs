using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Authentication.Registration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Security;

// Test-only adapter. It is intentionally NOT part of Server or Production setup.
internal sealed class MemoryRegistrationRepository : IRegistrationRepository
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<Guid, RegistrationChallenge> _challenges = [];
    private List<RegisteredClientAccount> _accounts = [];
    internal IReadOnlyList<RegistrationChallenge> Challenges => _challenges.Values.ToArray();
    internal IReadOnlyList<RegisteredClientAccount> Accounts => _accounts.ToArray();
    internal bool FailOnConsume { get; set; }
    internal bool ForceCreateConflict { get; set; }

    public async Task<T> ExecuteAsync<T>(
        Func<IRegistrationTransaction, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var changes = new Dictionary<Guid, RegistrationChallenge>(_challenges);
            var accounts = new List<RegisteredClientAccount>(_accounts);
            var tx = new Transaction(changes, accounts, this);
            T result = await action(tx, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Commit atomically only when the whole callback succeeds.
            _challenges = changes;
            _accounts = accounts;
            return result;
        }
        finally { _gate.Release(); }
    }

    internal Task AddExistingAsync(string username, string email) => ExecuteAsync(async (tx, ct) =>
    {
        await tx.TryCreateClientAsync(new RegisteredClientAccount(
            Guid.NewGuid(), "Existing", username, email,
            new PasswordHash("test-existing", 1, "", ""), DateTimeOffset.UtcNow), ct);
        return true;
    });

    private sealed class Transaction(
        Dictionary<Guid, RegistrationChallenge> challenges,
        List<RegisteredClientAccount> accounts,
        MemoryRegistrationRepository owner) : IRegistrationTransaction
    {
        private static bool Same(string x, string y) =>
            string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
        public Task<bool> AccountExistsAsync(string username, string email, CancellationToken ct) =>
            Task.FromResult(accounts.Any(x => Same(x.Username, username) || Same(x.Email, email)));
        public Task<RegistrationChallenge?> FindAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(challenges.GetValueOrDefault(id));
        public Task<IReadOnlyList<RegistrationChallenge>> FindRecentAsync(
            string username, string email, DateTimeOffset sinceUtc, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RegistrationChallenge>>(challenges.Values.Where(x =>
                x.CreatedAtUtc >= sinceUtc && (Same(x.Username, username) || Same(x.Email, email))).ToArray());
        public Task InvalidateOutstandingAsync(string username, string email, CancellationToken ct)
        {
            foreach (RegistrationChallenge x in challenges.Values.ToArray())
                if (!x.IsUsed && (Same(x.Username, username) || Same(x.Email, email)))
                    challenges[x.Id] = x with { IsUsed = true };
            return Task.CompletedTask;
        }
        public Task SaveAsync(RegistrationChallenge value, CancellationToken ct)
        {
            if (owner.FailOnConsume && value.IsUsed)
                throw new InvalidOperationException("simulated-consume-failure");
            challenges[value.Id] = value;
            return Task.CompletedTask;
        }
        public async Task<bool> TryCreateClientAsync(RegisteredClientAccount account, CancellationToken ct)
        {
            if (owner.ForceCreateConflict || await AccountExistsAsync(account.Username, account.Email, ct))
                return false;
            accounts.Add(account);
            return true;
        }
    }
}

internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    internal void Advance(TimeSpan time) => _now += time;
}

internal sealed class CapturingSender : IRegistrationCodeSender
{
    internal List<(string Email, string Otp)> Sent { get; } = [];
    internal bool Fail { get; set; }
    internal bool Cancel { get; set; }
    internal Func<Task>? AfterSend { get; set; }
    public async Task SendAsync(string email, string otp, DateTimeOffset expiry, CancellationToken ct = default)
    {
        Sent.Add((email, otp));
        if (Cancel) throw new OperationCanceledException(ct);
        if (Fail) throw new InvalidOperationException("simulated-smtp-failure");
        if (AfterSend is not null) await AfterSend();
    }
}

internal sealed class CountingHasher : IPasswordHasher
{
    private readonly Pbkdf2PasswordHasher _real = new();
    internal int Calls { get; private set; }
    internal Action? BeforeHash { get; set; }
    public PasswordHash HashPassword(string password)
    {
        Calls++;
        BeforeHash?.Invoke();
        return _real.HashPassword(password);
    }
    public bool VerifyPassword(string password, PasswordHash hash) => _real.VerifyPassword(password, hash);
    public bool NeedsRehash(PasswordHash hash) => _real.NeedsRehash(hash);
}

internal sealed class Fixture
{
    internal MemoryRegistrationRepository Repository { get; } = new();
    internal CapturingSender Sender { get; } = new();
    internal CountingHasher Hasher { get; } = new();
    internal ManualClock Clock { get; } = new();
    internal byte[] Secret { get; } = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    internal RegistrationService Service { get; }
    internal Fixture() => Service = NewService();
    internal RegistrationService NewService() => new(Repository, Sender, Hasher, Secret, Clock);
    internal RequestRegistrationOtpRequest Profile(string suffix = "") =>
        new("Nguyen Tuan Hiep", "client" + suffix, "client" + suffix + "@example.test");
    internal Task<RegistrationResponse> RequestAsync() => Service.RequestOtpAsync(Profile());
    internal async Task<RegistrationResponse> VerifiedAsync()
    {
        RegistrationResponse request = await RequestAsync();
        return await Service.VerifyOtpAsync(new(request.RegistrationId!.Value, Sender.Sent.Last().Otp));
    }
    internal CompleteRegistrationRequest Completion(RegistrationResponse verification, string password = "Password!123") =>
        new(verification.RegistrationId!.Value, verification.VerificationToken!, password, password);
}

