using System.Text.Json;
using NetCafeManager.Shared.Networking;

const string secret = "SYNTHETIC_SECRET_DO_NOT_LOG";
var request = new NetworkMessage(secret + "\n", secret, secret, secret,
    JsonSerializer.SerializeToElement(new { password = secret, otp = secret, token = secret, machineKey = secret }))
    { ErrorCode = secret, Message = secret };
string line = NetworkLogMetadata.Format(request);
if (line.Contains(secret, StringComparison.Ordinal) || line.Contains('\n')) throw new Exception("Untrusted value leaked");
Console.WriteLine("PASS: Untrusted strings and payload excluded");
string id = Guid.NewGuid().ToString("N");
line = NetworkLogMetadata.Format(request with { Id = id, Type = NetworkMessageTypes.AuthLogin, ReplyTo = null, ErrorCode = "AUTH_INVALID_CREDENTIALS" });
if (!line.Contains(id) || !line.Contains("AUTH_LOGIN") || !line.Contains("INVALID_CREDENTIALS") || line.Contains(secret)) throw new Exception("Metadata missing or unsafe");
Console.WriteLine("PASS: Known metadata retained");
Console.WriteLine("NetworkLogSmoke complete.");
