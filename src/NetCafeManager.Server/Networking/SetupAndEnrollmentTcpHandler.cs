using System.Text.Json;
using System.Text.Json.Serialization;
using NetCafeManager.Server.Administration;
using NetCafeManager.Server.Machines;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Networking;

/// <summary>
/// Handles unauthenticated first-time bootstrap and one-time machine enrollment
/// commands prior to normal machine handshake and login.
/// </summary>
public sealed class SetupAndEnrollmentTcpHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly SystemSetupService? _setup;
    private readonly MachineEnrollmentService? _enrollment;
    private readonly decimal _fallbackHourlyRate;

    public SetupAndEnrollmentTcpHandler(
        SystemSetupService? setup = null,
        MachineEnrollmentService? enrollment = null,
        decimal fallbackHourlyRate = 10_000m)
    {
        _setup = setup;
        _enrollment = enrollment;
        _fallbackHourlyRate = fallbackHourlyRate > 0m ? fallbackHourlyRate : 10_000m;
    }

    public async Task<NetworkMessage?> HandleAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        string? remoteIpAddress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (request.Type is not (
            NetworkMessageTypes.SetupGetStatus or
            NetworkMessageTypes.SetupInitializeFirstAdmin or
            NetworkMessageTypes.MachineEnrollComplete))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (context.User is not null || context.SessionToken is not null)
        {
            return NetworkResponseFactory.Error(
                request,
                "SETUP_SESSION_ACTIVE",
                "Không thể thực hiện thiết lập ban đầu trên kết nối đã đăng nhập.");
        }

        try
        {
            switch (request.Type)
            {
                case NetworkMessageTypes.SetupGetStatus:
                {
                    if (_setup is null)
                    {
                        return NetworkResponseFactory.Error(
                            request,
                            "SETUP_NOT_CONFIGURED",
                            "Server chưa cấu hình dịch vụ thiết lập ban đầu.");
                    }

                    SetupStatusResponse status = await _setup.GetStatusAsync(
                        _fallbackHourlyRate,
                        cancellationToken);
                    return NetworkResponseFactory.Result(request, status);
                }

                case NetworkMessageTypes.SetupInitializeFirstAdmin:
                {
                    if (_setup is null)
                    {
                        return NetworkResponseFactory.Error(
                            request,
                            "SETUP_NOT_CONFIGURED",
                            "Server chưa cấu hình dịch vụ khởi tạo Admin đầu tiên.");
                    }

                    if (request.Data.ValueKind != JsonValueKind.Object ||
                        request.Data.Deserialize<InitializeFirstAdminRequest>(JsonOptions) is not { } payload)
                    {
                        return InvalidRequest(request);
                    }

                    AdminResult<InitializeFirstAdminResponse> result =
                        await _setup.InitializeFirstAdminAsync(
                            payload,
                            remoteIpAddress,
                            cancellationToken);
                    return NetworkResponseFactory.Result(request, result);
                }

                case NetworkMessageTypes.MachineEnrollComplete:
                {
                    if (_enrollment is null)
                    {
                        return NetworkResponseFactory.Error(
                            request,
                            "ENROLLMENT_NOT_CONFIGURED",
                            "Server chưa cấu hình dịch vụ ghép máy trạm.");
                    }

                    if (request.Data.ValueKind != JsonValueKind.Object ||
                        request.Data.Deserialize<CompleteMachineEnrollmentRequest>(JsonOptions) is not { } payload)
                    {
                        return InvalidRequest(request);
                    }

                    SessionResult<MachineEnrollmentCompletedDto> result =
                        await _enrollment.CompleteEnrollmentAsync(
                            payload,
                            remoteIpAddress,
                            cancellationToken);
                    return NetworkResponseFactory.Result(request, result);
                }

                default:
                    return null;
            }
        }
        catch (JsonException)
        {
            return InvalidRequest(request);
        }
    }

    private static NetworkMessage InvalidRequest(NetworkMessage request) =>
        NetworkResponseFactory.Error(
            request,
            "SETUP_INVALID_REQUEST",
            "Dữ liệu yêu cầu thiết lập hoặc ghép máy không hợp lệ.");
}
