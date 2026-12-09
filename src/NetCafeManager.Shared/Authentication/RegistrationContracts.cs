namespace NetCafeManager.Shared.Authentication;

// These types use the existing TCP envelope. Server provides RegistrationTcpHandler;
// the production host enables it after Quan supplies the transactional SQL adapter.
public static class RegistrationMessageTypes
{
    public const string RequestOtp = "REGISTER_REQUEST_OTP";
    public const string VerifyOtp = "REGISTER_VERIFY_OTP";
    public const string Complete = "REGISTER_COMPLETE";
}

// Password is sent only at completion, never stored with a pending OTP.
public sealed record RequestRegistrationOtpRequest(string FullName, string Username, string Email);

public sealed record VerifyRegistrationOtpRequest(Guid RegistrationId, string Otp)
{
    public override string ToString() => nameof(VerifyRegistrationOtpRequest) + " [REDACTED]";
}

public sealed record CompleteRegistrationRequest(
    Guid RegistrationId, string VerificationToken, string Password, string ConfirmPassword)
{
    public override string ToString() => nameof(CompleteRegistrationRequest) + " [REDACTED]";
}

public sealed record RegistrationResponse(
    bool IsSuccess,
    string? ErrorCode,
    string Message,
    Guid? RegistrationId = null,
    DateTimeOffset? ExpiresAtUtc = null,
    DateTimeOffset? ResendAvailableAtUtc = null,
    string? VerificationToken = null)
{
    public override string ToString() =>
        $"RegistrationResponse {{ IsSuccess = {IsSuccess}, ErrorCode = {ErrorCode} }}";
}

