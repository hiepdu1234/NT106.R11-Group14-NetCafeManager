using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetCafeManager.Server.Logging;
using NetCafeManager.Shared.Networking;

namespace NetCafeManager.Server.Networking;

/// <summary>Decides what the log file says about requests and broken connections.</summary>
internal static partial class RequestLog
{
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(1);

    // Sent by every machine every few seconds. One by one they would hide the rest.
    private static readonly HashSet<string> Repeating = new(StringComparer.Ordinal)
    {
        NetworkMessageTypes.MachineHeartbeat,
        NetworkMessageTypes.MachineRemoteCommandPoll,
        NetworkMessageTypes.MachineProcessReport,
        NetworkMessageTypes.MachineUpdateCheck,
        NetworkMessageTypes.MachineUpdateDownload,
        NetworkMessageTypes.MachineUpdateReport,
        NetworkMessageTypes.AdminHealthGet,
        NetworkMessageTypes.AdminUpdateOverview
    };

    /// <summary>One line for request and reply. Neither content nor message, only the codes.</summary>
    internal static void Served(NetworkMessage request, NetworkMessage response, TimeSpan elapsed)
    {
        bool failed = response.IsSuccess == false;
        bool slow = elapsed >= Slow;
        if (!failed && !slow && Repeating.Contains(request.Type))
        {
            return;
        }

        // The codes of the envelope are few; the one inside says which rule refused.
        // "code" only of an error: elsewhere it can be one that opens something.
        string? code = ResponseMetadata.ReadString(
            response.Data,
            response.Type == NetworkMessageTypes.Error ? "code" : "errorCode");
        ServerLog.ToFile(
            failed || slow ? LogLevel.Warning : LogLevel.Info,
            "REQUEST",
            text: null,
            error: null,
            ("success", !failed),
            ("error", failed && response.ErrorCode is not null ? ResponseMetadata.NormalizeCode(response.ErrorCode) : null),
            ("code", failed && code is not null && Code().IsMatch(code) ? code : null),
            ("elapsedMs", (long)elapsed.TotalMilliseconds));
    }

    internal static void ConnectionFailed(Exception error)
    {
        string text = $"Loi ket noi: {error.GetType().Name}";
        switch (error)
        {
            // A cable, a computer switched off, or a connection this server closed itself.
            case IOException or SocketException or OperationCanceledException or ObjectDisposedException:
                ServerLog.Info("CONNECTION_LOST", text, ("reason", error.GetType().Name));
                break;
            // Not what a client of ours sends.
            case InvalidDataException or JsonException:
                ServerLog.Warning("BAD_MESSAGE", text, ("reason", error.GetType().Name));
                break;
            default:
                ServerLog.Error("REQUEST_FAILED", text, error);
                break;
        }
    }

    [GeneratedRegex("^[A-Z0-9_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Code();
}
