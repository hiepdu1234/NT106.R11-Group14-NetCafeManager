using NetCafeManager.Shared.Networking;

namespace NetCafeManager.Client.Networking;

public sealed class ServerPushMessageEventArgs : EventArgs
{
    public ServerPushMessageEventArgs(NetworkMessage message) => Message = message;
    public NetworkMessage Message { get; }
}
