namespace NetCafeManager.Client.Networking;

public sealed record ServerConnectionOptions(
    string ServerHost,
    int Port,
    string MachineName,
    bool UseTls = false,
    string? ExpectedCertificateSha256 = null);
