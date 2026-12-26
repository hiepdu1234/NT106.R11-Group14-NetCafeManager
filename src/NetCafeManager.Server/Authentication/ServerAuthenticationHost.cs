using System.Security.Cryptography;
using NetCafeManager.Server.Administration;
using NetCafeManager.Server.Authentication.Registration;
using NetCafeManager.Server.Authentication.TwoFactor;
using NetCafeManager.Server.Networking;

namespace NetCafeManager.Server.Authentication;

/// <summary>Construct once per Server process so sessions and limits are shared.</summary>
public sealed class ServerAuthenticationHost
{
    public AuthenticationServices Services { get; }
    public AuthTcpHandler LoginHandler { get; }
    public PasswordResetTcpHandler PasswordResetHandler { get; }
    public RegistrationTcpHandler? RegistrationHandler { get; }
    public TwoFactorTcpHandler TwoFactorHandler { get; }

    private ServerAuthenticationHost(
        AuthenticationServices services,
        AdministrativeAuditService audit,
        TimeProvider clock)
    {
        Services = services;
        LoginHandler = new AuthTcpHandler(services.Authentication, audit);
        PasswordResetHandler = new PasswordResetTcpHandler(services.PasswordReset);
        TwoFactorHandler = new TwoFactorTcpHandler(services.TwoFactor, audit, clock);
        if (services.Registration is not null)
            RegistrationHandler = new RegistrationTcpHandler(services.Registration, clock);
    }

    public static ServerAuthenticationHost CreateForSqlServer(
        ServerAuthenticationConfiguration configuration,
        IRegistrationRepository? registrationRepository = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.RegistrationEnabled && registrationRepository is null)
            throw new InvalidOperationException(
                "Registration is enabled but the production SQL registration repository has not been wired.");
        TimeProvider clock = timeProvider ?? TimeProvider.System;
        byte[] secret = configuration.CopyOtpHashSecret();
        try
        {
            AuthenticationServices services = AuthenticationSetup.CreateServicesForSqlServer(
                configuration.ConnectionString, new MailKitPasswordResetCodeSender(configuration.Smtp),
                secret, clock, configuration.PasswordHashIterations,
                configuration.RegistrationEnabled ? registrationRepository : null,
                configuration.RegistrationEnabled ? new MailKitRegistrationCodeSender(configuration.Smtp) : null);
            return new ServerAuthenticationHost(
                services,
                new AdministrativeAuditService(configuration.ConnectionString, clock),
                clock);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
