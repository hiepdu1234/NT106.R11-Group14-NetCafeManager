using System.Text.Json;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Networking;

namespace NetCafeManager.Server.Authorization;

/// <summary>
/// Requests for which being logged in is not enough: the administrator must have shown the
/// password, or a code of the authenticator app, within the last minutes. It protects a
/// window that was left open.
/// </summary>
internal static class StepUpPolicy
{
    internal static readonly TimeSpan Validity = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static bool IsRequired(NetworkMessage request) => request.Type switch
    {
        NetworkMessageTypes.AdminBlockPolicySave or
        NetworkMessageTypes.AdminBlockPolicyToggle or
        NetworkMessageTypes.AdminUpdateStart or
        NetworkMessageTypes.AdminTwoFactorBegin or
        NetworkMessageTypes.AdminTwoFactorDisable or
        NetworkMessageTypes.AdminTwoFactorNewRecoveryCodes => true,
        NetworkMessageTypes.AdminRemoteCommandQueue => !IsHarmlessCommand(request.Data),
        _ => false
    };

    // Read exactly as the handler reads it, and name what is harmless: a new command, or a
    // spelling not known here, asks again.
    private static bool IsHarmlessCommand(JsonElement data)
    {
        try
        {
            return data.Deserialize<QueueRemoteCommandRequest>(JsonOptions)?.CommandType is
                RemoteCommandTypes.LockComputer or
                RemoteCommandTypes.UnlockComputer or
                RemoteCommandTypes.LogoutComputer;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
