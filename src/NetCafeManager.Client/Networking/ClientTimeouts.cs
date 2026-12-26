namespace NetCafeManager.Client.Networking;

/// <summary>
/// How long the client waits for the server. Giving up on a request that is already on its way
/// closes the connection, and with it the customer's session, so every limit must outlast a
/// slow database. SQL Server was seen to stall for 13 seconds on a PC short of memory.
/// </summary>
internal static class ClientTimeouts
{
    internal static readonly TimeSpan Connect = TimeSpan.FromSeconds(10);

    // The server gives up on its own SQL commands after 30 seconds.
    internal static readonly TimeSpan Reply = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan OtpReply = TimeSpan.FromSeconds(33);

    // Requests go out one at a time: outlast the slowest one in front.
    internal static readonly TimeSpan Queue = TimeSpan.FromSeconds(35);

    // Connecting, then proving the machine key or pairing.
    internal static readonly TimeSpan ConnectAndVerify = Connect + Reply + TimeSpan.FromSeconds(5);

    // A button press: its turn in the queue, its reply, and the short requests that follow.
    internal static readonly TimeSpan UserAction = Queue + Reply + TimeSpan.FromSeconds(10);
}
