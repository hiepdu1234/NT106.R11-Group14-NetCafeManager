using System.Text.Json;
using System.Text.Json.Serialization;
using NetCafeManager.Server.Authentication.Registration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;

namespace NetCafeManager.Server.Networking;

/// <summary>
/// Ready for composition after Quan supplies the production SQL repository.
/// This handler does not install a test repository or alter the existing UI.
/// </summary>
public sealed class RegistrationTcpHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly RegistrationService _registration;
    private readonly TimeProvider _clock;
    private readonly RegistrationSourceRateLimiter _sourceLimits;

    public RegistrationTcpHandler(RegistrationService registration, TimeProvider? timeProvider = null,
        RegistrationSourceRateLimiter? sourceLimits = null)
    {
        _registration = registration ?? throw new ArgumentNullException(nameof(registration));
        _clock = timeProvider ?? TimeProvider.System;
        _sourceLimits = sourceLimits ?? new RegistrationSourceRateLimiter(_clock);
    }

    public async Task<NetworkMessage?> HandleAsync(
        NetworkMessage request, TcpConnectionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (request.Type is not (RegistrationMessageTypes.RequestOtp or
            RegistrationMessageTypes.VerifyOtp or RegistrationMessageTypes.Complete))
            return null;
        cancellationToken.ThrowIfCancellationRequested();
        if (context.VerifiedMachine is not { } machine || context.HeartbeatTimedOut ||
            machine.ExpiresAt <= _clock.GetUtcNow())
            return NetworkResponseFactory.Error(request, "REGISTRATION_MACHINE_REQUIRED",
                "Machine handshake is required before registration.");
        if (context.User is not null || context.SessionToken is not null ||
            context.ActiveUsageSession is not null)
            return NetworkResponseFactory.Error(request, "REGISTRATION_SESSION_ACTIVE",
                "Log out before registering a new account.");
        if (!_sourceLimits.TryAcquire(machine.ComputerId, request.Type == RegistrationMessageTypes.RequestOtp))
            return NetworkResponseFactory.Error(request, "REGISTRATION_RATE_LIMITED",
                "Too many registration requests. Please wait before trying again.");
        if (request.Data.ValueKind != JsonValueKind.Object) return InvalidRequest(request);

        // Deserialize only inside this catch: repository/SMTP failures are not
        // misclassified as malformed client JSON, and cancellation propagates.
        object? payload;
        try
        {
            payload = request.Type switch
            {
                RegistrationMessageTypes.RequestOtp => request.Data.Deserialize<RequestRegistrationOtpRequest>(JsonOptions),
                RegistrationMessageTypes.VerifyOtp => request.Data.Deserialize<VerifyRegistrationOtpRequest>(JsonOptions),
                _ => request.Data.Deserialize<CompleteRegistrationRequest>(JsonOptions)
            };
        }
        catch (JsonException) { return InvalidRequest(request); }

        RegistrationResponse response = payload switch
        {
            RequestRegistrationOtpRequest value => await _registration.RequestOtpAsync(value, cancellationToken),
            VerifyRegistrationOtpRequest value => await _registration.VerifyOtpAsync(value, cancellationToken),
            CompleteRegistrationRequest value => await _registration.CompleteAsync(value, cancellationToken),
            _ => new RegistrationResponse(false, "REGISTRATION_INVALID_REQUEST", "Invalid registration request.")
        };
        return NetworkResponseFactory.Result(request, response);
    }

    private static NetworkMessage InvalidRequest(NetworkMessage request) =>
        NetworkResponseFactory.Error(request, "REGISTRATION_INVALID_REQUEST", "Invalid registration request.");
}
