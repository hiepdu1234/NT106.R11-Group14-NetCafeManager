using NetCafeManager.Server.Administration;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Operations;

namespace NetCafeManager.Server.Operations;

/// <summary>Shows the state of the server and starts a backup by hand.</summary>
internal sealed class OperationsTcpHandler(
    HealthMonitor health,
    DatabaseBackupJob backups,
    AdministrativeAuditService? audit = null)
{
    internal async Task<NetworkMessage?> HandleAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.User is not { Role: UserRole.Administrator } user)
        {
            return null;
        }

        return request.Type switch
        {
            NetworkMessageTypes.AdminHealthGet => NetworkResponseFactory.Result(
                request,
                await health.GetAsync(cancellationToken)),
            NetworkMessageTypes.AdminBackupNow => NetworkResponseFactory.Result(
                request,
                await StartBackupAsync(user, context)),
            _ => null
        };
    }

    private async Task<AdminResult<BackupStatus>> StartBackupAsync(
        AuthenticatedUser user,
        TcpConnectionContext context)
    {
        if (backups.RequestNow() is { } refused)
        {
            return AdminResult<BackupStatus>.Failure("BACKUP_NOT_STARTED", refused);
        }

        const string started = "Đã bắt đầu sao lưu CSDL.";
        if (audit is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (!await audit.TryRecordAsync(
                    user,
                    NetworkMessageTypes.AdminBackupNow,
                    "Database",
                    targetId: null,
                    succeeded: true,
                    started,
                    timeout.Token,
                    context.VerifiedMachine?.MachineName))
            {
                ServerLog.Warning(
                    "AUDIT_NOT_WRITTEN",
                    $"Khong ghi duoc nhat ky quan tri: {NetworkMessageTypes.AdminBackupNow}",
                    ("action", NetworkMessageTypes.AdminBackupNow));
            }
        }

        return AdminResult<BackupStatus>.Success(backups.GetStatus(), started);
    }
}
