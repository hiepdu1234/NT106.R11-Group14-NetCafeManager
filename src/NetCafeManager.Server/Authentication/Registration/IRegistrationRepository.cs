namespace NetCafeManager.Server.Authentication.Registration;

/// <summary>
/// Quan implements this using a SQL transaction and a cross-process lock.
/// Serialize registration state transitions across ALL service instances.
/// Roll back every change if the callback throws or cancellation occurs.
/// Never retry a callback implicitly: it may perform password hashing.
/// The test-only implementation must never be registered in Production.
/// </summary>
public interface IRegistrationRepository
{
    Task<T> ExecuteAsync<T>(
        Func<IRegistrationTransaction, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default);
}

/// <summary>Valid only during ExecuteAsync. Implementations must not log parameters.</summary>
public interface IRegistrationTransaction
{
    // Case-insensitive identity checks; include inactive/existing accounts.
    Task<bool> AccountExistsAsync(string username, string email, CancellationToken cancellationToken);

    Task<RegistrationChallenge?> FindAsync(Guid registrationId, CancellationToken cancellationToken);

    // ALL recent challenges matching EITHER identity, including used/locked rows.
    // Returning only the newest row could hide a lockout behind another identity.
    Task<IReadOnlyList<RegistrationChallenge>> FindRecentAsync(
        string username, string email, DateTimeOffset sinceUtc, CancellationToken cancellationToken);

    Task InvalidateOutstandingAsync(string username, string email, CancellationToken cancellationToken);

    Task SaveAsync(RegistrationChallenge challenge, CancellationToken cancellationToken);

    // Atomic unique username/email enforcement must also cover Admin-created accounts.
    // Return false on uniqueness conflict, without leaving this transaction unusable.
    Task<bool> TryCreateClientAsync(RegisteredClientAccount account, CancellationToken cancellationToken);
}

