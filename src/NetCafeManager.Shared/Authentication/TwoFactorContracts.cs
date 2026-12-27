namespace NetCafeManager.Shared.Authentication;

public static class TwoFactorErrorCodes
{
    /// <summary>The password was right; the login goes on with AUTH_LOGIN_SECOND_FACTOR.</summary>
    public const string CodeRequired = "AUTH_SECOND_FACTOR_REQUIRED";
    public const string CodeInvalid = "AUTH_SECOND_FACTOR_INVALID";
    public const string CodeAlreadyUsed = "AUTH_SECOND_FACTOR_USED";
    public const string LoginExpired = "AUTH_SECOND_FACTOR_EXPIRED";

    /// <summary>A dangerous command was refused until AUTH_STEP_UP brings the password.</summary>
    public const string StepUpPassword = "STEP_UP_PASSWORD_REQUIRED";

    /// <summary>The same for an account with two-factor login: it brings a code.</summary>
    public const string StepUpCode = "STEP_UP_CODE_REQUIRED";
}

/// <param name="Code">Six digits of the authenticator app, or a recovery code.</param>
public sealed record SecondFactorRequest(string? Code);

/// <param name="Proof">A code when the account uses two-factor login, else its password.</param>
public sealed record StepUpRequest(string? Proof);

public sealed record StepUpResponse(
    bool IsSuccess,
    string? ErrorCode,
    string Message,
    DateTimeOffset? ValidUntil);

public sealed record TwoFactorStatus(
    bool IsEnabled,
    DateTimeOffset? EnabledAt,
    int RecoveryCodesLeft);

/// <summary>Shown once while two-factor login is being turned on; never stored by the client.</summary>
public sealed record TwoFactorSetup(string SecretBase32, string Uri);

/// <summary>Shown once; the server keeps only hashes.</summary>
public sealed record TwoFactorRecoveryCodes(IReadOnlyList<string> Codes);
