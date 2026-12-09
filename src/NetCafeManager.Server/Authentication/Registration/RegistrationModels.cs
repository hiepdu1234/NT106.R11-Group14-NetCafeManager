using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Security;

namespace NetCafeManager.Server.Authentication.Registration;

public sealed record RegistrationChallenge(
    Guid Id,
    string FullName,
    string Username,
    string Email,
    string OtpHashBase64,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset ResendAvailableAtUtc,
    int FailedAttempts = 0,
    bool IsDelivered = false,
    bool IsUsed = false,
    string? VerificationTokenHashBase64 = null);

// There is deliberately no caller-settable Role, Balance or EmailVerified field.
public sealed record RegisteredClientAccount(
    Guid Id, string FullName, string Username, string Email,
    PasswordHash PasswordHash, DateTimeOffset CreatedAtUtc)
{
    public UserRole Role => UserRole.Client;
    public decimal Balance => 0m;
    public bool IsActive => true;
    public bool EmailVerified => true;
}

