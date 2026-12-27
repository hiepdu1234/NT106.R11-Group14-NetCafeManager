using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Machines;

/// <summary>
/// The stored type of a workstation. A pairing code sets it. A machine paired before types
/// existed has none until its first administrator action or its first customer session.
/// </summary>
public sealed class MachineDeviceTypeService
{
    private readonly DbContextOptions<NetCafeDbContext> _options;

    public MachineDeviceTypeService(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
    }

    public static bool IsKnown(string? deviceType) =>
        deviceType is MachineDeviceTypes.Client or MachineDeviceTypes.Administration;

    public static string RequiredFor(UserRole role) =>
        role == UserRole.Administrator
            ? MachineDeviceTypes.Administration
            : MachineDeviceTypes.Client;

    /// <summary>Stores the type only when the machine has none, and returns the stored one.</summary>
    public Task<string?> EnsureAsync(
        int computerId,
        string deviceType,
        CancellationToken cancellationToken = default)
    {
        EnsureKnown(deviceType);
        return SqlConcurrency.RetryAsync(
            async () =>
            {
                await using var db = new NetCafeDbContext(_options);
                await db.Computers
                    .Where(row => row.Id == computerId && row.DeviceType == null)
                    .ExecuteUpdateAsync(
                        row => row.SetProperty(computer => computer.DeviceType, deviceType),
                        cancellationToken);
                return await db.Computers
                    .Where(row => row.Id == computerId)
                    .Select(row => row.DeviceType)
                    .SingleOrDefaultAsync(cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// For the server console only (--set-machine-type): the way back when no administration
    /// machine is left. Returns false when the machine does not exist.
    /// </summary>
    public Task<bool> SetByNameAsync(
        string computerName,
        string deviceType,
        CancellationToken cancellationToken = default)
    {
        EnsureKnown(deviceType);
        return SqlConcurrency.RetryAsync(
            async () =>
            {
                await using var db = new NetCafeDbContext(_options);
                return await db.Computers
                    .Where(row => row.Name == computerName)
                    .ExecuteUpdateAsync(
                        row => row.SetProperty(computer => computer.DeviceType, deviceType),
                        cancellationToken) > 0;
            },
            cancellationToken);
    }

    private static void EnsureKnown(string deviceType)
    {
        if (!IsKnown(deviceType))
        {
            throw new ArgumentException("Unknown machine type.", nameof(deviceType));
        }
    }
}
