
using System.Text.Json;
using NetCafeManager.Server.Administration;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Networking;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Authentication;

public sealed class AuthTcpHandler
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private static readonly TimeSpan AuditTimeout = TimeSpan.FromSeconds(5);

    private readonly AuthenticationService _authentication;
    private readonly AdministrativeAuditService? _audit;

    public AuthTcpHandler(
        AuthenticationService authentication,
        AdministrativeAuditService? audit = null)
    {
        _authentication = authentication
            ?? throw new ArgumentNullException(nameof(authentication));
        _audit = audit;
    }

    internal AuthenticationService Authentication => _authentication;

    public async Task<NetworkMessage?> HandleAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        return request.Type switch
        {
            NetworkMessageTypes.AuthLogin => await LoginAsync(request, context, cancellationToken),
            NetworkMessageTypes.AuthLoginSecondFactor =>
                await CompleteLoginAsync(request, context, cancellationToken),
            NetworkMessageTypes.AuthStepUp => await StepUpAsync(request, context, cancellationToken),
            NetworkMessageTypes.AuthLogout => await LogoutAsync(request, context),
            _ => null
        };
    }

    private async Task<NetworkMessage> LogoutAsync(
        NetworkMessage request,
        TcpConnectionContext context)
    {
        await AbandonPendingLoginAsync(context);
        bool revoked = context.SessionToken is not null &&
                       _authentication.Logout(context.SessionToken);
        context.ClearAuthentication();
        return NetworkResponseFactory.Result(request, new
        {
            isSuccess = revoked,
            message = revoked
                ? "Đăng xuất thành công."
                : "Phiên đăng nhập không còn hiệu lực."
        });
    }

    // Somebody knows the password but did not have the phone: worth a line in the log.
    private async Task AbandonPendingLoginAsync(TcpConnectionContext context)
    {
        if (context is not { PendingLogin: { } abandoned, VerifiedMachine: { } machine })
        {
            return;
        }

        context.PendingLogin = null;
        await RecordAsync(
            abandoned.Account,
            NetworkMessageTypes.AuthLogin,
            machine,
            context.RemoteIpAddress,
            succeeded: false,
            "Đúng mật khẩu nhưng không nhập mã xác thực hai lớp.");
    }

    private async Task<NetworkMessage> LoginAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        // Không tin việc Desktop tự báo loại thiết bị. Mọi tài khoản chỉ được
        // đăng nhập sau khi Server đã hoàn tất challenge-response của máy.
        if (context.VerifiedMachine is not { } machine)
        {
            return NetworkResponseFactory.Error(
                request,
                "AUTH_MACHINE_REQUIRED",
                "Thiết bị phải được Server xác thực trước khi đăng nhập.");
        }

        if (context.ActiveUsageSession is not null)
        {
            return NetworkResponseFactory.Error(
                request,
                "AUTH_ACTIVE_USAGE_SESSION",
                "Hãy kết thúc phiên sử dụng trước khi đăng nhập lại.");
        }

        LoginRequest? loginRequest;

        try
        {
            loginRequest = request.Data.Deserialize<LoginRequest>(
                JsonOptions);
        }
        catch (JsonException)
        {
            return CreateInvalidRequestResponse(request);
        }

        if (loginRequest is null)
        {
            return CreateInvalidRequestResponse(request);
        }

        await AbandonPendingLoginAsync(context);
        LoginOutcome outcome = await _authentication.LoginFromAsync(
            loginRequest,
            AddressOf(context, machine),
            cancellationToken);
        LoginResponse result = outcome.Response;

        if ((result.IsSuccess || outcome.Pending is not null) &&
            outcome.Account is { } account &&
            machine.DeviceType is { } deviceType &&
            deviceType != MachineDeviceTypeService.RequiredFor(account.Role))
        {
            // The type comes from the database, whatever the settings of the desktop say.
            if (result.SessionToken is { } token)
            {
                _authentication.Logout(token);
            }

            result = LoginResponse.Failure(
                AuthorizationGate.DeviceTypeMismatchCode,
                AuthorizationGate.DeviceTypeMismatchMessage(account.Role));
        }
        else if (outcome.Pending is { } pending)
        {
            if (context.Capabilities.Contains(ProtocolCapabilities.TwoFactorLogin))
            {
                // Logged when the code is given, or not given.
                context.PendingLogin = pending;
                return NetworkResponseFactory.Result(request, result);
            }

            result = LoginResponse.Failure(
                "AUTH_CLIENT_UPDATE_REQUIRED",
                "Tài khoản này đã bật xác thực hai lớp nhưng phần mềm trên máy này là bản cũ. Hãy cài bản đi cùng Server.");
        }

        await RecordAdministratorLoginAsync(outcome, result, machine, context.RemoteIpAddress);
        if (outcome.PasswordRejected)
        {
            await Task.Delay(LoginThrottle.DelayAfter(outcome.Failures), cancellationToken);
        }

        Accept(result, context);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> CompleteLoginAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (context.VerifiedMachine is not { } machine || context.PendingLogin is not { } pending)
        {
            return NetworkResponseFactory.Result(request, LoginResponse.Failure(
                TwoFactorErrorCodes.LoginExpired,
                "Hãy nhập tên đăng nhập và mật khẩu trước."));
        }

        LoginOutcome outcome = await _authentication.CompleteLoginAsync(
            pending,
            Read<SecondFactorRequest>(request)?.Code,
            AddressOf(context, machine),
            cancellationToken);
        LoginResponse result = outcome.Response;
        if (outcome.NowBlocked)
        {
            result = LoginResponse.Failure(
                "AUTH_RATE_LIMITED",
                $"Nhập sai mã xác thực quá nhiều lần. Vui lòng đăng nhập lại sau {LoginThrottle.Window.TotalMinutes:0} phút.");
        }

        if (result.IsSuccess || outcome.PasswordRejected)
        {
            await RecordAsync(
                pending.Account,
                NetworkMessageTypes.AuthLogin,
                machine,
                context.RemoteIpAddress,
                result.IsSuccess,
                result.IsSuccess
                    ? "Đăng nhập quản trị thành công, có xác thực hai lớp."
                    : "Đúng mật khẩu nhưng sai mã xác thực hai lớp." + BlockedNote(outcome.NowBlocked));
        }

        // Another code may be tried; anything else ends this login.
        if (result.ErrorCode is not (TwoFactorErrorCodes.CodeInvalid or TwoFactorErrorCodes.CodeAlreadyUsed))
        {
            context.PendingLogin = null;
        }

        if (outcome.PasswordRejected)
        {
            await Task.Delay(LoginThrottle.DelayAfter(outcome.Failures), cancellationToken);
        }

        Accept(result, context);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> StepUpAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (context.VerifiedMachine is not { } machine ||
            context is not { User: { Role: UserRole.Administrator } user, SessionToken: { } token } ||
            !_authentication.TryValidateSession(token, out _))
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_AUTHORIZATION_REQUIRED",
                "Cần đăng nhập bằng tài khoản quản trị viên để thực hiện thao tác này.");
        }

        StepUpOutcome outcome = await _authentication.StepUpAsync(
            user,
            Read<StepUpRequest>(request)?.Proof,
            AddressOf(context, machine),
            cancellationToken);
        context.SteppedUpUntil = outcome.Response.ValidUntil;
        if (outcome.Response.IsSuccess || outcome.Rejected)
        {
            await RecordAsync(
                user,
                NetworkMessageTypes.AuthStepUp,
                machine,
                context.RemoteIpAddress,
                outcome.Response.IsSuccess,
                outcome.Response.IsSuccess
                    ? "Đã xác thực lại để thực hiện thao tác nguy hiểm."
                    : "Xác thực lại không đúng." +
                      BlockedNote(outcome.Failures >= LoginThrottle.FailuresPerAccountAndAddress));
        }

        if (outcome.Rejected)
        {
            await Task.Delay(LoginThrottle.DelayAfter(outcome.Failures), cancellationToken);
        }

        return NetworkResponseFactory.Result(request, outcome.Response);
    }

    private static string AddressOf(TcpConnectionContext context, VerifiedMachine machine) =>
        string.IsNullOrEmpty(context.RemoteIpAddress)
            ? machine.MachineName
            : context.RemoteIpAddress;

    private static T? Read<T>(NetworkMessage request) where T : class
    {
        try
        {
            return request.Data.Deserialize<T>(JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Accept(LoginResponse result, TcpConnectionContext context)
    {
        if (result.IsSuccess &&
            result.User is not null &&
            result.SessionToken is not null)
        {
            if (context.SessionToken is not null)
            {
                _authentication.Logout(context.SessionToken);
            }

            context.User = result.User;
            context.SessionToken = result.SessionToken;
            context.RevocationNotice = null;
            context.SteppedUpUntil = null;
            context.TwoFactorSetup = null;
        }
    }

    // Attempts refused by a limit are not stored: a guesser could fill the table with them.
    // The attempt that causes the block is stored and says so.
    private async Task RecordAdministratorLoginAsync(
        LoginOutcome outcome,
        LoginResponse result,
        VerifiedMachine machine,
        string? address)
    {
        bool passwordAccepted = outcome.Response.IsSuccess || outcome.Pending is not null;
        if (outcome.Account is not { Role: UserRole.Administrator } account ||
            !(passwordAccepted || outcome.PasswordRejected))
        {
            return;
        }

        string description = result.IsSuccess
            ? "Đăng nhập quản trị thành công."
            : result.ErrorCode == AuthorizationGate.DeviceTypeMismatchCode
                ? "Đúng mật khẩu nhưng bị từ chối vì đây không phải máy quản trị."
                : passwordAccepted
                    ? "Đúng mật khẩu nhưng phần mềm trên máy là bản cũ, không nhập được mã xác thực hai lớp."
                    : !account.IsActive
                        ? "Bị từ chối vì tài khoản đang khóa."
                        : "Sai mật khẩu.";
        await RecordAsync(
            account,
            NetworkMessageTypes.AuthLogin,
            machine,
            address,
            result.IsSuccess,
            description + BlockedNote(outcome.NowBlocked));
    }

    private static string BlockedNote(bool nowBlocked) =>
        nowBlocked
            ? $" Đã tạm chặn đăng nhập từ địa chỉ này trong {LoginThrottle.Window.TotalMinutes:0} phút."
            : string.Empty;

    private Task RecordAsync(
        UserAccount account,
        string action,
        VerifiedMachine machine,
        string? address,
        bool succeeded,
        string description) =>
        RecordAsync(
            new AuthenticatedUser(account.Id, account.Username, account.Role, 0m),
            action,
            machine,
            address,
            succeeded,
            description);

    private async Task RecordAsync(
        AuthenticatedUser administrator,
        string action,
        VerifiedMachine machine,
        string? address,
        bool succeeded,
        string description)
    {
        if (_audit is null)
        {
            return;
        }

        string from = string.IsNullOrEmpty(address) ? string.Empty : $" Địa chỉ: {address}.";
        using var timeout = new CancellationTokenSource(AuditTimeout);
        if (!await _audit.TryRecordAsync(
                administrator,
                action,
                "Computer",
                machine.MachineName,
                succeeded,
                description + from,
                timeout.Token,
                machine.MachineName))
        {
            ServerLog.Warning("AUDIT_NOT_WRITTEN", "Khong ghi duoc nhat ky dang nhap quan tri.", ("action", action));
        }
    }

    // Giữ overload tương thích. AUTH_LOGIN qua overload này sẽ bị từ chối
    // vì không có trạng thái xác thực máy trong TcpConnectionContext.
    public Task<NetworkMessage?> HandleAsync(
        NetworkMessage request,
        CancellationToken cancellationToken = default) =>
        HandleAsync(request, new TcpConnectionContext(), cancellationToken);

    private static NetworkMessage CreateInvalidRequestResponse(
        NetworkMessage request)
    {
        return NetworkResponseFactory.Error(
            request,
            "AUTH_INVALID_REQUEST",
            "Dữ liệu đăng nhập không hợp lệ.");
    }
}

