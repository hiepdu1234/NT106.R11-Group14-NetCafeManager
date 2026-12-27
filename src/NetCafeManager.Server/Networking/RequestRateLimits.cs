using System.Text.Json;
using NetCafeManager.Shared.Networking;

namespace NetCafeManager.Server.Networking;

/// <summary>
/// Limits for the requests anyone can send before proving anything. Pairing codes, the first
/// set-up and registration have their own limits; failed logins are counted in
/// <see cref="Authentication.LoginThrottle"/>.
/// </summary>
internal sealed class RequestRateLimits(TimeProvider clock)
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan QuarterHour = TimeSpan.FromMinutes(15);

    // One address may stand for a whole room behind a router, one name only for one machine.
    // The name is counted per address: a stranger who keeps using the name of a machine must
    // block only himself, not the machine.
    private readonly WindowCounter _handshakesPerAddress = new(200, Minute, clock);
    private readonly WindowCounter _handshakesPerMachine = new(40, Minute, clock);
    private readonly WindowCounter _setupPerAddress = new(60, Minute, clock);
    private readonly WindowCounter _recoveryMailsPerAddress = new(10, QuarterHour, clock);
    private readonly WindowCounter _recoveryCodesPerAddress = new(30, QuarterHour, clock);

    /// <summary>Returns the refusal to send back, or null when the request is within its limit.</summary>
    internal NetworkMessage? Check(NetworkMessage request, string address)
    {
        bool accepted = request.Type switch
        {
            NetworkMessageTypes.MachineHandshakeBegin =>
                _handshakesPerAddress.TryAdd(address) &&
                _handshakesPerMachine.TryAdd($"{address}|{ReadMachineName(request.Data)}"),
            NetworkMessageTypes.SetupGetStatus =>
                _setupPerAddress.TryAdd(address),
            NetworkMessageTypes.AuthForgotPassword =>
                _recoveryMailsPerAddress.TryAdd(address),
            NetworkMessageTypes.AuthVerifyOtp or NetworkMessageTypes.AuthResetPassword =>
                _recoveryCodesPerAddress.TryAdd(address),
            _ => true
        };

        return accepted
            ? null
            : NetworkResponseFactory.Error(
                request,
                "RATE_LIMITED",
                "Máy này gửi quá nhiều yêu cầu. Vui lòng chờ một lát rồi thử lại.");
    }

    private static string ReadMachineName(JsonElement data)
    {
        string name = data.ValueKind == JsonValueKind.Object &&
                      data.TryGetProperty("machineName", out JsonElement value) &&
                      value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim()
            : string.Empty;
        return name.Length <= 50 ? name : name[..50];
    }
}
