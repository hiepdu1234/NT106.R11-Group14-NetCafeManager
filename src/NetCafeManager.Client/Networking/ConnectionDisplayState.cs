namespace NetCafeManager.Client.Networking;

// UI-only status, not an authentication or authorization decision.
internal enum ConnectionDisplayState
{
    NotConnected, Connecting, Connected, AuthenticatingMachine,
    MachineVerified, AwaitingHeartbeat, Lost, Reconnecting, Rejected,
    InvalidCertificate, TlsFailed, ConnectionFailed
}

internal sealed class MachineHandshakeRejectedException : InvalidOperationException
{
    internal MachineHandshakeRejectedException() : base("Server từ chối xác thực máy. Kiểm tra cấu hình thiết bị.") { }
}

/// <summary>This program and the server have no protocol version in common.</summary>
internal sealed class ProtocolVersionRejectedException(string message) : InvalidOperationException(message);

/// <summary>The server refused a dangerous command until the administrator confirms who they are.</summary>
/// <param name="needsCode">True for a code of the authenticator app, false for the password.</param>
internal sealed class StepUpRequiredException(string message, bool needsCode) : InvalidOperationException(message)
{
    internal bool NeedsCode { get; } = needsCode;
}

internal sealed class ServerCertificateRejectedException : System.Security.Authentication.AuthenticationException
{
    internal ServerCertificateRejectedException(Exception inner)
        : base("Chứng thư TLS không hợp lệ hoặc không khớp cấu hình.", inner) { }
}
