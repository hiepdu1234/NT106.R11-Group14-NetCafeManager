using System.Collections.Frozen;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Networking;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Authorization;

public enum AccessLevel
{
    /// <summary>First set-up, pairing, machine handshake and password recovery.</summary>
    Public,

    /// <summary>The connection has proved the key of a paired machine.</summary>
    VerifiedMachine,

    /// <summary>A valid login whose role fits the type of the machine.</summary>
    SignedIn,

    /// <summary>An administrator on an administration machine.</summary>
    Administrator
}

/// <param name="DeniedCode">Error code the client already knows for this kind of request.</param>
public sealed record AccessRule(AccessLevel Level, string DeniedCode);

/// <summary>
/// The single place that decides whether a request may reach a handler. A message type
/// without a rule is refused. Everything is read from what the server itself attached to the
/// connection; role and machine type in the message are never used, and a MachineId that is
/// not the machine of the connection is refused. The handlers keep their own checks as a
/// second line.
/// </summary>
public sealed class AuthorizationGate
{
    private static readonly FrozenDictionary<string, AccessRule> Rules = BuildRules();

    private readonly AuthenticationService? _authentication;
    private readonly MachineDeviceTypeService? _deviceTypes;
    private readonly TimeProvider _clock;

    public AuthorizationGate(
        AuthenticationService? authentication,
        MachineDeviceTypeService? deviceTypes = null,
        TimeProvider? timeProvider = null)
    {
        _authentication = authentication;
        _deviceTypes = deviceTypes;
        _clock = timeProvider ?? TimeProvider.System;
    }

    public static IReadOnlyDictionary<string, AccessRule> AccessRules => Rules;

    /// <summary>Returns the refusal to send back, or null when the request may proceed.</summary>
    public async Task<NetworkMessage?> CheckAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (!Rules.TryGetValue(request.Type ?? string.Empty, out AccessRule? rule))
        {
            return NetworkResponseFactory.Error(request, "E001", "Lệnh chưa được hỗ trợ.");
        }

        if (rule.Level == AccessLevel.Public)
        {
            return null;
        }

        if (context.VerifiedMachine is not { } machine)
        {
            return NetworkResponseFactory.Error(
                request,
                rule.DeniedCode,
                "Thiết bị phải được Server xác thực trước khi thực hiện thao tác này.");
        }

        if (machine.ExpiresAt <= _clock.GetUtcNow())
        {
            return NetworkResponseFactory.Error(
                request,
                rule.DeniedCode,
                "Xác thực máy trạm đã hết hạn. Vui lòng kết nối lại.");
        }

        if (!string.IsNullOrWhiteSpace(request.MachineId) &&
            !string.Equals(
                request.MachineId.Trim(),
                machine.MachineName,
                StringComparison.OrdinalIgnoreCase))
        {
            return NetworkResponseFactory.Error(
                request,
                "MACHINE_ID_MISMATCH",
                "Thông điệp ghi tên máy khác với máy đã được Server xác thực.");
        }

        if (rule.Level == AccessLevel.VerifiedMachine)
        {
            return null;
        }

        if (!IsSignedIn(context))
        {
            return NetworkResponseFactory.Error(
                request,
                rule.DeniedCode,
                "Phiên đăng nhập không còn hiệu lực. Vui lòng đăng nhập lại.");
        }

        UserRole role = context.User!.Role;
        if (rule.Level == AccessLevel.Administrator && role != UserRole.Administrator)
        {
            return NetworkResponseFactory.Error(
                request,
                rule.DeniedCode,
                "Cần đăng nhập bằng tài khoản quản trị viên để thực hiện thao tác này.");
        }

        string required = MachineDeviceTypeService.RequiredFor(role);
        string? deviceType = machine.DeviceType;
        if (deviceType is null && rule.Level == AccessLevel.Administrator && _deviceTypes is not null)
        {
            // Paired before the server kept types: the first administrator action decides.
            deviceType = await _deviceTypes.EnsureAsync(
                machine.ComputerId,
                required,
                cancellationToken);
            context.VerifiedMachine = machine with { DeviceType = deviceType };
        }

        if (deviceType is not null && deviceType != required)
        {
            return NetworkResponseFactory.Error(
                request,
                DeviceTypeMismatchCode,
                DeviceTypeMismatchMessage(role));
        }

        return rule.Level == AccessLevel.Administrator &&
               StepUpPolicy.IsRequired(request) &&
               !(context.SteppedUpUntil > _clock.GetUtcNow())
            ? await AskAgainAsync(request, context, cancellationToken)
            : null;
    }

    private async Task<NetworkMessage> AskAgainAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        bool byCode = await _authentication!.UsesSecondFactorAsync(
            context.User!.Id,
            cancellationToken);
        string message = byCode
            ? "Thao tác này cần xác thực lại bằng mã trong ứng dụng xác thực."
            : "Thao tác này cần xác thực lại bằng mật khẩu.";
        return NetworkResponseFactory.Error(
            request,
            byCode ? TwoFactorErrorCodes.StepUpCode : TwoFactorErrorCodes.StepUpPassword,
            context.Capabilities.Contains(ProtocolCapabilities.StepUp)
                ? message
                : message + " Phần mềm quản trị trên máy này là bản cũ, hãy cài bản đi cùng Server.");
    }

    public const string DeviceTypeMismatchCode = "AUTH_DEVICE_TYPE_MISMATCH";

    public static string DeviceTypeMismatchMessage(UserRole role) =>
        role == UserRole.Administrator
            ? "Tài khoản quản trị chỉ dùng được trên máy quản trị. Server đang ghi nhận máy này là máy khách."
            : "Server đang ghi nhận máy này là máy quản trị, không dùng cho tài khoản khách hàng.";

    private bool IsSignedIn(TcpConnectionContext context) =>
        context.User is { } user &&
        !string.IsNullOrWhiteSpace(context.SessionToken) &&
        _authentication is not null &&
        _authentication.TryValidateSession(context.SessionToken, out UserSession? session) &&
        session?.UserId == user.Id;

    private static FrozenDictionary<string, AccessRule> BuildRules()
    {
        var rules = new Dictionary<string, AccessRule>(StringComparer.Ordinal);
        void Add(AccessLevel level, string deniedCode, params string[] types)
        {
            foreach (string type in types)
            {
                rules.Add(type, new AccessRule(level, deniedCode));
            }
        }

        Add(AccessLevel.Public, string.Empty,
            NetworkMessageTypes.ProtocolHello,
            NetworkMessageTypes.SetupGetStatus,
            NetworkMessageTypes.SetupInitializeFirstAdmin,
            NetworkMessageTypes.MachineEnrollComplete,
            NetworkMessageTypes.MachineHandshakeBegin,
            NetworkMessageTypes.MachineHandshakeComplete,
            NetworkMessageTypes.AuthForgotPassword,
            NetworkMessageTypes.AuthVerifyOtp,
            NetworkMessageTypes.AuthResetPassword,
            NetworkMessageTypes.AuthLogout);

        Add(AccessLevel.VerifiedMachine, "HEARTBEAT_MACHINE_REQUIRED",
            NetworkMessageTypes.MachineHeartbeat);
        Add(AccessLevel.VerifiedMachine, "COMMAND_MACHINE_REQUIRED",
            NetworkMessageTypes.MachineRemoteCommandPoll,
            NetworkMessageTypes.MachineRemoteCommandResult);
        Add(AccessLevel.VerifiedMachine, "PROCESS_MACHINE_REQUIRED",
            NetworkMessageTypes.MachineProcessReport);
        Add(AccessLevel.VerifiedMachine, "UPDATE_MACHINE_REQUIRED",
            NetworkMessageTypes.MachineUpdateCheck,
            NetworkMessageTypes.MachineUpdateDownload,
            NetworkMessageTypes.MachineUpdateReport);
        Add(AccessLevel.VerifiedMachine, "AUTH_MACHINE_REQUIRED",
            NetworkMessageTypes.AuthLogin,
            NetworkMessageTypes.AuthLoginSecondFactor);
        Add(AccessLevel.VerifiedMachine, "REGISTRATION_MACHINE_REQUIRED",
            RegistrationMessageTypes.RequestOtp,
            RegistrationMessageTypes.VerifyOtp,
            RegistrationMessageTypes.Complete);

        Add(AccessLevel.SignedIn, "SESSION_AUTHENTICATION_REQUIRED",
            NetworkMessageTypes.SessionStart,
            NetworkMessageTypes.SessionGetActive,
            NetworkMessageTypes.SessionEnd);
        Add(AccessLevel.SignedIn, "PURCHASE_AUTH_REQUIRED",
            NetworkMessageTypes.ProductPurchase,
            NetworkMessageTypes.ProductList);

        Add(AccessLevel.Administrator, "ADMIN_AUTHORIZATION_REQUIRED",
            NetworkMessageTypes.AuthStepUp,
            NetworkMessageTypes.AdminTwoFactorStatus,
            NetworkMessageTypes.AdminTwoFactorBegin,
            NetworkMessageTypes.AdminTwoFactorEnable,
            NetworkMessageTypes.AdminTwoFactorDisable,
            NetworkMessageTypes.AdminTwoFactorNewRecoveryCodes,
            NetworkMessageTypes.AdminCustomerList,
            NetworkMessageTypes.AdminCustomerCreate,
            NetworkMessageTypes.AdminCustomerUpdate,
            NetworkMessageTypes.AdminHourPackageList,
            NetworkMessageTypes.AdminHourPackageSave,
            NetworkMessageTypes.AdminTopUp,
            NetworkMessageTypes.AdminTopUpHistory,
            NetworkMessageTypes.AdminInventoryList,
            NetworkMessageTypes.AdminInventorySave,
            NetworkMessageTypes.AdminInventoryAdjust,
            NetworkMessageTypes.AdminInventoryDelete,
            NetworkMessageTypes.AdminInvoiceList,
            NetworkMessageTypes.AdminInvoiceSessionList,
            NetworkMessageTypes.AdminInvoiceCreate,
            NetworkMessageTypes.AdminInvoiceSetStatus,
            NetworkMessageTypes.AdminRefundCreate,
            NetworkMessageTypes.AdminRefundHistory,
            NetworkMessageTypes.AdminMachineList,
            NetworkMessageTypes.AdminMachineSetStatus,
            NetworkMessageTypes.AdminMachineHistoryList,
            NetworkMessageTypes.AdminMachineCreateEnrollment,
            NetworkMessageTypes.AdminMachineRevokeKey,
            NetworkMessageTypes.AdminRemoteCommandQueue,
            NetworkMessageTypes.AdminRemoteCommandHistory,
            NetworkMessageTypes.AdminWakeOnLan,
            NetworkMessageTypes.AdminHostLanInfo,
            NetworkMessageTypes.AdminProcessSnapshotList,
            NetworkMessageTypes.AdminBlockPolicyList,
            NetworkMessageTypes.AdminBlockPolicySave,
            NetworkMessageTypes.AdminBlockPolicyToggle,
            NetworkMessageTypes.AdminViolationList,
            NetworkMessageTypes.AdminStatisticsOverview,
            NetworkMessageTypes.AdminAuditList,
            NetworkMessageTypes.AdminCloudSyncStatus,
            NetworkMessageTypes.AdminHealthGet,
            NetworkMessageTypes.AdminBackupNow,
            NetworkMessageTypes.AdminUpdateOverview,
            NetworkMessageTypes.AdminUpdateStart,
            NetworkMessageTypes.AdminUpdateCancel);

        return rules.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
