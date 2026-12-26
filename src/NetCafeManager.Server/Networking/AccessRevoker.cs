using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Sessions;

namespace NetCafeManager.Server.Networking;

/// <param name="EndReason">Stored with the usage session, 30 characters at most.</param>
/// <param name="Message">Shown to the person at the machine.</param>
public sealed record AccessRevocation(string EndReason, string Message)
{
    public static readonly AccessRevocation AccountLocked = new(
        "KhoaTaiKhoan",
        "Tài khoản đã bị quản trị viên khóa. Server đã kết thúc phiên sử dụng.");

    public static readonly AccessRevocation PasswordChanged = new(
        "DoiMatKhau",
        "Mật khẩu của tài khoản vừa được đổi. Hãy đăng nhập lại bằng mật khẩu mới.");
}

/// <summary>
/// Takes every right away from an account that was locked or got a new password: its login
/// tokens, its usage session and the login of each connection it uses. The machine itself
/// stays connected, because the administrator still has to reach it.
/// </summary>
public sealed class AccessRevoker
{
    private static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(10);

    private readonly SessionManager _sessions;
    private readonly UsageSessionService _usageSessions;
    private readonly MachineConnectionRegistry _connections;

    internal AccessRevoker(
        SessionManager sessions,
        UsageSessionService usageSessions,
        MachineConnectionRegistry connections)
    {
        _sessions = sessions;
        _usageSessions = usageSessions;
        _connections = connections;
    }

    /// <summary>
    /// Call it after the change of the account is stored. Returns how many usage sessions were
    /// ended. Never throws: the change itself is done and must not be reported as failed.
    /// </summary>
    public async Task<int> RevokeAsync(Guid accountId, AccessRevocation revocation)
    {
        _sessions.RevokeAllForUser(accountId);

        // Each connection drops its login, and a session opened at this very moment, before
        // its next request. A live client sends one every two seconds.
        _connections.RevokeAccess(accountId, revocation);

        using var timeout = new CancellationTokenSource(StoreTimeout);
        try
        {
            return await _usageSessions.EndForAccountAsync(
                accountId,
                revocation.EndReason,
                timeout.Token);
        }
        catch (Exception ex)
        {
            ServerLog.Error("SESSION_NOT_CLOSED", $"Chua dong duoc phien khi thu hoi quyen: {ex.GetType().Name}", ex);
            return 0;
        }
    }
}
