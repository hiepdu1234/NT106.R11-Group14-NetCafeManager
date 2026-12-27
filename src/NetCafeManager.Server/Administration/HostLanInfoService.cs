using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;

namespace NetCafeManager.Server.Administration;

public sealed class HostLanInfoService
{
    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly IPAddress _listenAddress;
    private readonly int _port;
    private readonly bool _tlsEnabled;
    private readonly string? _certificateSha256;
    private readonly decimal _fallbackHourlyRate;
    private readonly TimeProvider _clock;

    public HostLanInfoService(
        string connectionString,
        IPAddress listenAddress,
        int port,
        X509Certificate2? serverCertificate = null,
        decimal fallbackHourlyRate = 10_000m,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(listenAddress);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _listenAddress = listenAddress;
        _port = port;
        _tlsEnabled = serverCertificate is not null;
        _certificateSha256 = serverCertificate?.GetCertHashString(HashAlgorithmName.SHA256);
        _fallbackHourlyRate = fallbackHourlyRate > 0 ? fallbackHourlyRate : 10_000m;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<HostLanInfoSummary> GetSummaryAsync(
        AuthenticatedUser actor,
        int? activeBoundPort = null,
        CancellationToken cancellationToken = default)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            throw new UnauthorizedAccessException("Cần quyền Quản trị viên.");
        }

        decimal rate = _fallbackHourlyRate;
        await using (var db = new NetCafeDbContext(_options))
        {
            var settings = await db.SystemSettings
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.SettingsId == 1, cancellationToken);
            if (settings is { DefaultHourlyRate: > 0m })
            {
                rate = settings.DefaultHourlyRate;
            }
        }

        return new HostLanInfoSummary(
            Environment.MachineName,
            _listenAddress.ToString(),
            activeBoundPort is > 0 ? activeBoundPort.Value : _port,
            DiscoverLanIpv4Addresses(),
            _tlsEnabled,
            _certificateSha256,
            rate,
            _clock.GetUtcNow());
    }

    public static IReadOnlyList<string> DiscoverLanIpv4Addresses()
    {
        var results = new List<string>();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(unicast.Address))
                    {
                        continue;
                    }

                    string text = unicast.Address.ToString();
                    if (!text.StartsWith("169.254.", StringComparison.Ordinal) &&
                        !results.Contains(text, StringComparer.Ordinal))
                    {
                        results.Add(text);
                    }
                }
            }
        }
        catch
        {
            // Fallback gracefully if network interface enumeration is restricted.
        }

        if (results.Count == 0)
        {
            results.Add(IPAddress.Loopback.ToString());
        }

        return results;
    }
}
