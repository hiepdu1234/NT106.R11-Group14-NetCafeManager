using System.Security.Cryptography;
using System.Text.Json;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Administration;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;

namespace NetCafeManager.Server.Authentication.TwoFactor;

/// <summary>A secret that was shown but not confirmed with a code yet.</summary>
internal sealed record PendingTwoFactorSetup(Guid AccountId, byte[] Secret, DateTimeOffset ExpiresAt);

/// <summary>
/// Turns two-factor login on and off for the administrator of the connection. Who may do it,
/// and that the person was just asked again, is decided by the authorization gate.
/// </summary>
public sealed class TwoFactorTcpHandler
{
    private const string Issuer = "NetCafeManager";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan SetupLifetime = TimeSpan.FromMinutes(10);

    private readonly TwoFactorService _twoFactor;
    private readonly AdministrativeAuditService? _audit;
    private readonly TimeProvider _clock;

    public TwoFactorTcpHandler(
        TwoFactorService twoFactor,
        AdministrativeAuditService? audit = null,
        TimeProvider? clock = null)
    {
        _twoFactor = twoFactor ?? throw new ArgumentNullException(nameof(twoFactor));
        _audit = audit;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<NetworkMessage?> HandleAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (context.User is not { Role: UserRole.Administrator } user)
        {
            return null;
        }

        return request.Type switch
        {
            NetworkMessageTypes.AdminTwoFactorStatus => NetworkResponseFactory.Result(
                request,
                await _twoFactor.GetStatusAsync(user.Id, cancellationToken)),
            NetworkMessageTypes.AdminTwoFactorBegin => NetworkResponseFactory.Result(
                request,
                await BeginAsync(user, context, cancellationToken)),
            NetworkMessageTypes.AdminTwoFactorEnable => NetworkResponseFactory.Result(
                request,
                await EnableAsync(request, user, context, cancellationToken)),
            NetworkMessageTypes.AdminTwoFactorNewRecoveryCodes => NetworkResponseFactory.Result(
                request,
                await ReplaceRecoveryCodesAsync(user, context, cancellationToken)),
            NetworkMessageTypes.AdminTwoFactorDisable => NetworkResponseFactory.Result(
                request,
                await DisableAsync(user, context, cancellationToken)),
            _ => null
        };
    }

    private async Task<AdminResult<TwoFactorSetup>> BeginAsync(
        AuthenticatedUser user,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (await _twoFactor.IsEnabledAsync(user.Id, cancellationToken))
        {
            return AlreadyEnabled<TwoFactorSetup>();
        }

        byte[] secret = RandomNumberGenerator.GetBytes(Totp.SecretLength);
        context.TwoFactorSetup = new PendingTwoFactorSetup(
            user.Id,
            secret,
            _clock.GetUtcNow().Add(SetupLifetime));
        string text = Base32.Encode(secret);

        // Algorithm, digits and period are left out: these are the defaults of every app, and
        // some apps refuse a code that names them.
        string uri = $"otpauth://totp/{Issuer}:{Uri.EscapeDataString(user.Username)}" +
                     $"?secret={text}&issuer={Issuer}";
        return AdminResult<TwoFactorSetup>.Success(
            new TwoFactorSetup(text, uri),
            "Hãy quét mã QR bằng ứng dụng xác thực rồi nhập 6 số để xác nhận.");
    }

    private async Task<AdminResult<TwoFactorRecoveryCodes>> EnableAsync(
        NetworkMessage request,
        AuthenticatedUser user,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        if (context.TwoFactorSetup is not { } setup || setup.AccountId != user.Id || setup.ExpiresAt <= now)
        {
            context.TwoFactorSetup = null;
            return AdminResult<TwoFactorRecoveryCodes>.Failure(
                "TWO_FACTOR_SETUP_EXPIRED",
                "Mã QR đã hết hạn. Hãy bắt đầu lại.");
        }

        string code = ReadCode(request).Replace(" ", string.Empty, StringComparison.Ordinal);
        if (Totp.FindStep(setup.Secret, code, now) is not { } step)
        {
            return AdminResult<TwoFactorRecoveryCodes>.Failure(
                TwoFactorErrorCodes.CodeInvalid,
                "Mã chưa đúng. Hãy nhập 6 số đang hiện trong ứng dụng và kiểm tra giờ của điện thoại.");
        }

        TwoFactorRecoveryCodes? codes = await _twoFactor.EnableAsync(
            user.Id,
            setup.Secret,
            step,
            cancellationToken);
        CryptographicOperations.ZeroMemory(setup.Secret);
        context.TwoFactorSetup = null;
        if (codes is null)
        {
            return AlreadyEnabled<TwoFactorRecoveryCodes>();
        }

        await RecordAsync(user, context, NetworkMessageTypes.AdminTwoFactorEnable, "Đã bật xác thực hai lớp.");
        return AdminResult<TwoFactorRecoveryCodes>.Success(codes, "Đã bật xác thực hai lớp.");
    }

    private async Task<AdminResult<TwoFactorRecoveryCodes>> ReplaceRecoveryCodesAsync(
        AuthenticatedUser user,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (await _twoFactor.ReplaceRecoveryCodesAsync(user.Id, cancellationToken) is not { } codes)
        {
            return NotEnabled<TwoFactorRecoveryCodes>();
        }

        await RecordAsync(
            user,
            context,
            NetworkMessageTypes.AdminTwoFactorNewRecoveryCodes,
            "Đã tạo bộ mã khôi phục mới; các mã cũ không còn dùng được.");
        return AdminResult<TwoFactorRecoveryCodes>.Success(codes, "Đã tạo bộ mã khôi phục mới.");
    }

    private async Task<AdminResult<TwoFactorStatus>> DisableAsync(
        AuthenticatedUser user,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (!await _twoFactor.DisableAsync(user.Id, cancellationToken))
        {
            return NotEnabled<TwoFactorStatus>();
        }

        await RecordAsync(user, context, NetworkMessageTypes.AdminTwoFactorDisable, "Đã tắt xác thực hai lớp.");
        return AdminResult<TwoFactorStatus>.Success(
            new TwoFactorStatus(false, null, 0),
            "Đã tắt xác thực hai lớp.");
    }

    private async Task RecordAsync(
        AuthenticatedUser user,
        TcpConnectionContext context,
        string action,
        string description)
    {
        if (_audit is null)
        {
            return;
        }

        // The change is stored by now and must be logged even if the client has just left.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (!await _audit.TryRecordAsync(
                user,
                action,
                "Account",
                user.Username,
                succeeded: true,
                description,
                timeout.Token,
                context.VerifiedMachine?.MachineName))
        {
            ServerLog.Warning("AUDIT_NOT_WRITTEN", $"Khong ghi duoc nhat ky quan tri: {action}", ("action", action));
        }
    }

    private static string ReadCode(NetworkMessage request)
    {
        try
        {
            return request.Data.Deserialize<SecondFactorRequest>(JsonOptions)?.Code ?? string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static AdminResult<T> AlreadyEnabled<T>() => AdminResult<T>.Failure(
        "TWO_FACTOR_ALREADY_ENABLED",
        "Tài khoản này đã bật xác thực hai lớp. Hãy tắt trước nếu muốn đổi điện thoại.");

    private static AdminResult<T> NotEnabled<T>() => AdminResult<T>.Failure(
        "TWO_FACTOR_NOT_ENABLED",
        "Tài khoản này chưa bật xác thực hai lớp.");
}
