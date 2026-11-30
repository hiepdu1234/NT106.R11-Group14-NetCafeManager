namespace NetCafeManager.Client.Networking;

public sealed class ConnectionStateChangedEventArgs : EventArgs
{
    public ConnectionStateChangedEventArgs(ConnectionState previousState, ConnectionState state)
    {
        PreviousState = previousState;
        State = state;
    }

    public ConnectionState PreviousState { get; }
    public ConnectionState State { get; }
}
