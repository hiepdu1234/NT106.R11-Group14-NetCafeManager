using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Authentication.Registration;
using NetCafeManager.Server.Authentication.TwoFactor;

namespace NetCafeManager.Server.Authentication;

public sealed record AuthenticationServices(
    AuthenticationService Authentication,
    PasswordResetService PasswordReset,
    RegistrationService? Registration = null)
{
    /// <summary>The login tokens shared by the services above.</summary>
    public required SessionManager Sessions { get; init; }

    public required TwoFactorService TwoFactor { get; init; }
}

public static class AuthenticationSetup
{
    // Giữ API cũ cho các nơi chỉ cần đăng nhập/đăng xuất.
    public static AuthenticationService CreateForSqlServer(
        string connectionString,
        TimeProvider? timeProvider = null,
        int passwordHashIterations = Pbkdf2PasswordHasher.DefaultIterations)
    {
        var sessions = new SessionManager();
        return new AuthenticationService(
            new SqlServerUserAccountRepository(connectionString),
            new Pbkdf2PasswordHasher(passwordHashIterations),
            sessions,
            timeProvider);
    }

    // Server chỉ tạo bộ dịch vụ này một lần để đăng nhập và đặt lại mật khẩu
    // dùng chung SessionManager. Nhờ đó đổi mật khẩu sẽ thu hồi mọi phiên cũ.
    public static AuthenticationServices CreateServicesForSqlServer(
        string connectionString,
        IPasswordResetCodeSender codeSender,
        byte[] otpHashSecret,
        TimeProvider? timeProvider = null,
        int passwordHashIterations = Pbkdf2PasswordHasher.DefaultIterations,
        IRegistrationRepository? registrationRepository = null,
        IRegistrationCodeSender? registrationCodeSender = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(codeSender);
        ArgumentNullException.ThrowIfNull(otpHashSecret);
        if ((registrationRepository is null) != (registrationCodeSender is null))
            throw new ArgumentException("Registration repository and sender must be supplied together.");

        var sessions = new SessionManager();
        var passwordHasher = new Pbkdf2PasswordHasher(passwordHashIterations);
        var twoFactor = new TwoFactorService(
            connectionString,
            new TwoFactorProtector(otpHashSecret),
            timeProvider);
        var authentication = new AuthenticationService(
            new SqlServerUserAccountRepository(connectionString),
            passwordHasher,
            sessions,
            timeProvider,
            // Over all addresses. One address is stopped after five by LoginThrottle, so a
            // single guesser cannot lock an account for everybody.
            new LoginAttemptLimiter(
                timeProvider,
                maximumFailures: 20,
                failureWindow: LoginThrottle.Window,
                lockoutDuration: LoginThrottle.Window),
            twoFactor: twoFactor);
        var passwordReset = new PasswordResetService(
            connectionString,
            codeSender,
            passwordHasher,
            sessions,
            otpHashSecret,
            timeProvider);

        RegistrationService? registration = registrationRepository is null ? null :
            new RegistrationService(registrationRepository, registrationCodeSender!, passwordHasher,
                otpHashSecret, timeProvider);
        return new AuthenticationServices(authentication, passwordReset, registration)
        {
            Sessions = sessions,
            TwoFactor = twoFactor
        };
    }
}
