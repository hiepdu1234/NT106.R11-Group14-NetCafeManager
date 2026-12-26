using System.Text.Json;
using NetCafeManager.Server.Administration;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.Server.Updates;

/// <summary>Client updates: the questions of the machines and the orders of the administrator.</summary>
internal sealed class UpdateTcpHandler(ClientUpdateService updates, AdministrativeAuditService? audit = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal async Task<NetworkMessage?> HandleAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return request.Type switch
            {
                NetworkMessageTypes.MachineUpdateCheck or
                NetworkMessageTypes.MachineUpdateDownload or
                NetworkMessageTypes.MachineUpdateReport =>
                    context.VerifiedMachine is { } machine && !context.HeartbeatTimedOut
                        ? await HandleMachineAsync(request, machine, cancellationToken)
                        : NetworkResponseFactory.Error(
                            request,
                            "UPDATE_MACHINE_REQUIRED",
                            "Máy trạm phải được xác thực trước khi cập nhật."),
                NetworkMessageTypes.AdminUpdateOverview or
                NetworkMessageTypes.AdminUpdateStart or
                NetworkMessageTypes.AdminUpdateCancel
                    when context.User is { Role: UserRole.Administrator } user =>
                    await HandleAdministratorAsync(request, user, context.VerifiedMachine?.MachineName, cancellationToken),
                _ => null
            };
        }
        catch (JsonException)
        {
            return NetworkResponseFactory.Error(request, "UPDATE_INVALID_REQUEST", "Dữ liệu cập nhật không hợp lệ.");
        }
    }

    private async Task<NetworkMessage> HandleMachineAsync(
        NetworkMessage request,
        VerifiedMachine machine,
        CancellationToken cancellationToken) => request.Type switch
    {
        NetworkMessageTypes.MachineUpdateCheck => NetworkResponseFactory.Result(
            request,
            SessionResult<UpdateCheckResponse>.Success(
                new UpdateCheckResponse(await updates.CheckAsync(machine, cancellationToken)),
                "OK")),
        NetworkMessageTypes.MachineUpdateDownload => NetworkResponseFactory.Result(
            request,
            await updates.ReadAsync(machine, Read<UpdateDownloadRequest>(request), cancellationToken)),
        _ => NetworkResponseFactory.Result(
            request,
            await updates.ReportAsync(machine, Read<UpdateReport>(request), cancellationToken))
    };

    private async Task<NetworkMessage> HandleAdministratorAsync(
        NetworkMessage request,
        AuthenticatedUser user,
        string? sourceMachine,
        CancellationToken cancellationToken)
    {
        if (request.Type == NetworkMessageTypes.AdminUpdateOverview)
        {
            return NetworkResponseFactory.Result(request, await updates.GetOverviewAsync(user, cancellationToken));
        }

        if (request.Type == NetworkMessageTypes.AdminUpdateCancel)
        {
            AdminResult<int> cancelled = await updates.CancelAsync(user, Read<CancelUpdateRequest>(request), cancellationToken);
            await RecordAsync(user, request.Type, null, cancelled.IsSuccess, cancelled.Message, sourceMachine);
            return NetworkResponseFactory.Result(request, cancelled);
        }

        StartUpdateRequest order = Read<StartUpdateRequest>(request);
        AdminResult<IReadOnlyList<string>> started = await updates.StartAsync(user, order, cancellationToken);
        await RecordAsync(
            user,
            request.Type,
            UpdateVersions.TryParse(order.Version)?.ToString(),
            started.IsSuccess,
            started.IsSuccess
                ? $"{started.Message} Cài khi máy trống" +
                  (order.NotBefore is { } time ? $", từ {time.ToLocalTime():HH:mm dd/MM/yyyy}" : string.Empty) +
                  $". Máy: {string.Join(", ", started.Value!)}"
                : started.Message,
            sourceMachine);
        return NetworkResponseFactory.Result(request, started);
    }

    // The order itself is done by now, so a client that hung up must not stop this.
    private async Task RecordAsync(
        AuthenticatedUser user,
        string action,
        string? version,
        bool succeeded,
        string description,
        string? sourceMachine)
    {
        if (audit is null)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (!await audit.TryRecordAsync(
                user, action, "ClientUpdate", version, succeeded, description, timeout.Token, sourceMachine))
        {
            ServerLog.Warning("AUDIT_NOT_WRITTEN", $"Khong ghi duoc nhat ky quan tri: {action}", ("action", action));
        }
    }

    private static T Read<T>(NetworkMessage request) where T : class =>
        (request.Data.ValueKind == JsonValueKind.Object ? request.Data.Deserialize<T>(JsonOptions) : null)
        ?? throw new JsonException();
}
