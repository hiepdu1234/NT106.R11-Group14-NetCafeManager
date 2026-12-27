using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;

namespace NetCafeManager.Server.Machines;

public sealed class WakeOnLanService
{
    public const int MagicPacketSize = 102;
    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly TimeProvider _clock;
    private readonly Func<byte[], IPEndPoint, CancellationToken, Task<int>> _udpSender;

    public WakeOnLanService(
        string connectionString,
        TimeProvider? clock = null,
        Func<byte[], IPEndPoint, CancellationToken, Task<int>>? udpSender = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _clock = clock ?? TimeProvider.System;
        _udpSender = udpSender ?? SendUdpBroadcastAsync;
    }

    public async Task<AdminResult<WakeOnLanResponse>> SendWakeOnLanAsync(
        AuthenticatedUser actor,
        WakeOnLanRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return AdminResult<WakeOnLanResponse>.Failure(
                "WOL_FORBIDDEN",
                "Cần quyền Quản trị viên để gửi gói bật máy từ xa.");
        }

        if (request is null || request.ComputerId <= 0)
        {
            return AdminResult<WakeOnLanResponse>.Failure(
                "WOL_INVALID_COMPUTER",
                "Mã máy trạm không hợp lệ.");
        }

        int port = request.Port is 7 or 9 ? request.Port : 9;
        IPAddress broadcastIp = IPAddress.Broadcast;
        if (!string.IsNullOrWhiteSpace(request.BroadcastAddress))
        {
            if (!IPAddress.TryParse(request.BroadcastAddress.Trim(), out IPAddress? parsed) ||
                parsed.AddressFamily != AddressFamily.InterNetwork)
            {
                return AdminResult<WakeOnLanResponse>.Failure(
                    "WOL_INVALID_BROADCAST",
                    "Địa chỉ UDP Broadcast IPv4 không hợp lệ.");
            }

            broadcastIp = parsed;
        }

        await using var db = new NetCafeDbContext(_options);
        Computer? computer = await db.Computers.SingleOrDefaultAsync(
            row => row.Id == request.ComputerId,
            cancellationToken);
        if (computer is null)
        {
            return AdminResult<WakeOnLanResponse>.Failure(
                "WOL_MACHINE_NOT_FOUND",
                "Không tìm thấy máy trạm cần bật.");
        }

        string? rawMac = !string.IsNullOrWhiteSpace(request.MacAddressOverride)
            ? request.MacAddressOverride
            : computer.MacAddress;
        if (!TryParseMacAddress(rawMac, out byte[] macBytes, out string normalizedMac))
        {
            return AdminResult<WakeOnLanResponse>.Failure(
                "WOL_MAC_REQUIRED",
                "Máy trạm chưa có địa chỉ MAC hợp lệ (ví dụ AA:BB:CC:DD:EE:FF).");
        }

        if (!string.Equals(computer.MacAddress, normalizedMac, StringComparison.OrdinalIgnoreCase))
        {
            computer.MacAddress = normalizedMac;
            await db.SaveChangesAsync(cancellationToken);
        }

        byte[] packet = BuildMagicPacket(macBytes);
        var endpoint = new IPEndPoint(broadcastIp, port);
        int sentBytes = await _udpSender(packet, endpoint, cancellationToken);
        DateTimeOffset sentAt = _clock.GetUtcNow();

        return AdminResult<WakeOnLanResponse>.Success(
            new WakeOnLanResponse(
                computer.Id,
                computer.Name,
                normalizedMac,
                endpoint.ToString(),
                sentBytes,
                sentAt),
            $"Đã gửi gói Wake-on-LAN ({sentBytes} byte) tới {computer.Name} ({normalizedMac}).");
    }

    public static bool TryParseMacAddress(
        string? rawMac,
        out byte[] macBytes,
        out string normalizedMac)
    {
        macBytes = [];
        normalizedMac = string.Empty;
        if (string.IsNullOrWhiteSpace(rawMac))
        {
            return false;
        }

        Span<char> hexChars = stackalloc char[12];
        int count = 0;
        foreach (char ch in rawMac.Trim())
        {
            if (ch is ':' or '-' or '.')
            {
                continue;
            }

            if (!Uri.IsHexDigit(ch) || count >= 12)
            {
                return false;
            }

            hexChars[count++] = char.ToUpperInvariant(ch);
        }

        if (count != 12)
        {
            return false;
        }

        macBytes = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            macBytes[i] = byte.Parse(
                hexChars.Slice(i * 2, 2),
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture);
        }

        // Reject all-zero or broadcast FF:FF:FF:FF:FF:FF as target workstation MAC
        bool allZero = macBytes.All(b => b == 0x00);
        bool allFf = macBytes.All(b => b == 0xFF);
        if (allZero || allFf)
        {
            macBytes = [];
            return false;
        }

        normalizedMac = string.Join(":", macBytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        return true;
    }

    public static byte[] BuildMagicPacket(ReadOnlySpan<byte> macBytes)
    {
        if (macBytes.Length != 6)
        {
            throw new ArgumentException("Địa chỉ MAC phải gồm đúng 6 byte.", nameof(macBytes));
        }

        byte[] packet = new byte[MagicPacketSize];
        packet.AsSpan(0, 6).Fill(0xFF);
        for (int copy = 0; copy < 16; copy++)
        {
            macBytes.CopyTo(packet.AsSpan(6 + copy * 6, 6));
        }

        return packet;
    }

    private static async Task<int> SendUdpBroadcastAsync(
        byte[] packet,
        IPEndPoint endpoint,
        CancellationToken cancellationToken)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork)
        {
            EnableBroadcast = true
        };
        return await udp.SendAsync(packet, endpoint, cancellationToken);
    }
}
