namespace NetCafeManager.Server.Authentication.Registration;

public interface IRegistrationCodeSender
{
    // This is the only adapter that receives the plain OTP. Do not log it.
    Task SendAsync(
        string email, string otp, DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default);
}

