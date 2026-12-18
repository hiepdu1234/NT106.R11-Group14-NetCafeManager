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

internal sealed class ServerCertificateRejectedException : System.Security.Authentication.AuthenticationException
{
    internal ServerCertificateRejectedException(Exception inner)
        : base("Chứng thư TLS không hợp lệ hoặc không khớp cấu hình.", inner) { }
}
