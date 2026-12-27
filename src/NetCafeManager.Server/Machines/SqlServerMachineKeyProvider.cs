using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;

namespace NetCafeManager.Server.Machines;

/// <summary>
/// Resolves workstation HMAC keys from SQL Server (AES-256-GCM protected).
/// Revoked database keys always fail closed and never fall back to environment variables.
/// Unprovisioned legacy rows may optionally fall back to an environment provider.
/// </summary>
public sealed class SqlServerMachineKeyProvider : IMachineKeyProvider
{
    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly MachineKeyProtector _protector;
    private readonly IMachineKeyProvider? _fallbackProvider;

    public SqlServerMachineKeyProvider(
        string connectionString,
        MachineKeyProtector protector,
        IMachineKeyProvider? fallbackProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _fallbackProvider = fallbackProvider;
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
    }

    public bool TryGetKey(string machineName, out byte[] machineKey)
    {
        machineKey = [];
        string normalizedName = machineName?.Trim() ?? string.Empty;
        if (normalizedName.Length is 0 or > 50)
        {
            return false;
        }

        using var db = new NetCafeDbContext(_options);
        var record = db.Computers
            .AsNoTracking()
            .Where(row => row.Name == normalizedName)
            .Select(row => new
            {
                row.Name,
                row.ProtectedKeyBase64,
                row.KeyRevokedAtUtc
            })
            .SingleOrDefault();

        if (record is not null)
        {
            if (record.KeyRevokedAtUtc is not null)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(record.ProtectedKeyBase64))
            {
                return _protector.TryUnprotectKey(record.Name, record.ProtectedKeyBase64, out machineKey);
            }
        }

        return _fallbackProvider is not null &&
               _fallbackProvider.TryGetKey(normalizedName, out machineKey);
    }
}
