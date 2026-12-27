using NetCafeManager.Infrastructure.Persistence.Entities;

namespace NetCafeManager.Server.Registration;

public interface IRegistrationRepository
{
    Task<bool> UsernameExistsAsync(string username, CancellationToken cancellationToken = default);
    Task<bool> EmailExistsAsync(string email, CancellationToken cancellationToken = default);
    Task<Account?> FindAccountByUsernameOrEmailAsync(string identifier, CancellationToken cancellationToken = default);
    Task CreateAccountAsync(Account account, CancellationToken cancellationToken = default);
    Task SaveRegistrationOtpAsync(RegistrationOtp otp, CancellationToken cancellationToken = default);
    Task<RegistrationOtp?> FindActiveRegistrationOtpAsync(string identifier, CancellationToken cancellationToken = default);
    Task UpdateRegistrationOtpAsync(RegistrationOtp otp, CancellationToken cancellationToken = default);
    Task<bool> HasAdministratorAsync(CancellationToken cancellationToken = default);
    Task CreateFirstAdministratorAsync(Account administrator, CancellationToken cancellationToken = default);
}
