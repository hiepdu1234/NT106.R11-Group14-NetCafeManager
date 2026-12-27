using System.Data;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;

namespace NetCafeManager.Server.Registration;

/// <summary>Persistence-only repository for account registration and registration OTP.</summary>
public sealed class SqlServerRegistrationRepository : IRegistrationRepository
{
    private readonly DbContextOptions<NetCafeDbContext> _options;

    public SqlServerRegistrationRepository(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
    }

    public async Task<bool> UsernameExistsAsync(string username, CancellationToken cancellationToken = default)
    {
        string value = username?.Trim() ?? string.Empty;
        if (value.Length == 0) return false;
        await using var db = new NetCafeDbContext(_options);
        return await db.Accounts.AsNoTracking().AnyAsync(x => x.Username == value, cancellationToken);
    }

    public async Task<bool> EmailExistsAsync(string email, CancellationToken cancellationToken = default)
    {
        string value = email?.Trim() ?? string.Empty;
        if (value.Length == 0) return false;
        await using var db = new NetCafeDbContext(_options);
        return await db.Accounts.AsNoTracking().AnyAsync(x => x.Email == value, cancellationToken);
    }

    public async Task<Account?> FindAccountByUsernameOrEmailAsync(
        string identifier, CancellationToken cancellationToken = default)
    {
        string value = identifier?.Trim() ?? string.Empty;
        if (value.Length == 0) return null;
        await using var db = new NetCafeDbContext(_options);
        return await db.Accounts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Username == value || x.Email == value, cancellationToken);
    }

    public async Task CreateAccountAsync(Account account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        await using var db = new NetCafeDbContext(_options);
        db.Accounts.Add(account);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task SaveRegistrationOtpAsync(RegistrationOtp otp, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(otp);
        await using var db = new NetCafeDbContext(_options);
        db.RegistrationOtps.Add(otp);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<RegistrationOtp?> FindActiveRegistrationOtpAsync(
        string identifier, CancellationToken cancellationToken = default)
    {
        string value = identifier?.Trim() ?? string.Empty;
        if (value.Length == 0) return null;
        DateTime now = DateTime.UtcNow;
        await using var db = new NetCafeDbContext(_options);
        return await db.RegistrationOtps
            .Where(x => x.Identifier == value && !x.IsUsed && x.ExpiresAtUtc > now)
            .OrderByDescending(x => x.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task UpdateRegistrationOtpAsync(RegistrationOtp otp, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(otp);
        await using var db = new NetCafeDbContext(_options);
        db.RegistrationOtps.Update(otp);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> HasAdministratorAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new NetCafeDbContext(_options);
        return await db.Accounts.AsNoTracking()
            .AnyAsync(x => x.Role == "Administrator", cancellationToken);
    }

    public async Task CreateFirstAdministratorAsync(
        Account administrator, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(administrator);
        if (!string.Equals(administrator.Role, "Administrator", StringComparison.Ordinal))
            throw new ArgumentException("Tài khoản đầu tiên phải có Role Administrator.", nameof(administrator));

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);

        bool exists = await db.Accounts.AnyAsync(
            x => x.Role == "Administrator", cancellationToken);
        if (exists)
            throw new InvalidOperationException("Administrator đầu tiên đã được tạo.");

        db.Accounts.Add(administrator);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
