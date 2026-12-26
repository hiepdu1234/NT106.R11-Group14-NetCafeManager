using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using NetCafeManager.Client;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

// The client side of the protocol version, of "confirm who you are", of signed updates, and the
// QR code of two-factor login. Needs neither a database nor the real server.
if (UpdateTests.PlayStartedProgram(args)) return;
var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException("FAIL " + name);
    Console.WriteLine("PASS " + name);
}

// Answers a greeting with one fixed reply, everything else with success, and keeps what it got.
async Task<(List<NetworkMessage> Seen, Exception? Connecting, Exception? Sending)> TalkAsync(object greeting, string? errorCode = null, string? requestError = null, bool heartbeat = false)
{
    using var stop = new CancellationTokenSource(HeartbeatDefaults.Interval + TimeSpan.FromSeconds(15));
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var seen = new List<NetworkMessage>();
    Task server = Task.Run(async () =>
    {
        using TcpClient peer = await listener.AcceptTcpClientAsync(stop.Token);
        NetworkStream stream = peer.GetStream();
        while (await FrameProtocol.ReceiveAsync(stream, stop.Token) is { } request)
        {
            lock (seen) seen.Add(request);
            string? error = request.Type == NetworkMessageTypes.ProtocolHello ? errorCode : requestError;
            object data = error is not null ? new { code = error, message = "Lý do " + error }
                : request.Type == NetworkMessageTypes.ProtocolHello ? greeting : new { isSuccess = true };
            await FrameProtocol.SendAsync(stream, new NetworkMessage(Guid.NewGuid().ToString("N"),
                error is null ? NetworkMessageTypes.CommandResult : NetworkMessageTypes.Error, null, request.Id,
                JsonSerializer.SerializeToElement(data, web)), stop.Token);
        }
    });

    Exception? connecting = null, sending = null;
    await using (var gateway = new TcpServerGateway())
    {
        try
        {
            await gateway.ConnectAsync(new ServerConnectionOptions("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, "MAY-01"), stop.Token);
            try { await gateway.SendAsync<object, JsonElement>(NetworkMessageTypes.AdminMachineList, new { }, stop.Token); }
            catch (Exception ex) { sending = ex; }
            if (heartbeat)
            {
                gateway.StartHeartbeat("MAY-01");
                while (true)
                {
                    lock (seen) if (seen.Any(message => message.Type == NetworkMessageTypes.MachineHeartbeat)) break;
                    await Task.Delay(100, stop.Token);
                }
            }
        }
        catch (Exception ex) { connecting = ex; }
    }

    try { await server; } catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
    listener.Stop();
    return (seen, connecting, sending);
}

object Agreed(int version, bool success = true) => new ProtocolHelloResponse(success,
    success ? null : "PROTOCOL_VERSION_UNSUPPORTED", success ? "Được" : "Hãy cài bản mới", version, version, version, "9.9.9", []);

var talks = new[] { TalkAsync(Agreed(2), heartbeat: true), TalkAsync(new { }, errorCode: "E001", heartbeat: true) };
var (current, old) = (await talks[0], await talks[1]);
ProtocolHelloRequest hello = current.Seen[0].Data.Deserialize<ProtocolHelloRequest>(web)!;
Check(current.Connecting is null && current.Seen[0].Type == NetworkMessageTypes.ProtocolHello && current.Seen[0].ProtocolVersion is null, "the greeting is the first message and carries no version yet");
Check(hello is { MinimumVersion: 1, MaximumVersion: 2 } && hello.ProgramVersion == ProtocolVersions.OfProgram(typeof(QrCode).Assembly) && hello.Capabilities!.SequenceEqual(ProtocolCapabilities.All), "it tells the versions, the program and what it can do: " + hello.ProgramVersion);
Check(current.Seen.Count >= 3 && current.Seen.Skip(1).All(message => message.ProtocolVersion == 2) && current.Seen.Any(message => message.Type == NetworkMessageTypes.MachineHeartbeat), "every later message carries the agreed version, heartbeats too");

Check(old.Connecting is null && old.Seen.Count >= 3 && old.Seen.All(message => message.ProtocolVersion is null), "a server that does not know the greeting is used as before");

var refused = await TalkAsync(Agreed(0, success: false));
Check(refused is { Connecting: ProtocolVersionRejectedException { Message: "Hãy cài bản mới" }, Seen.Count: 1 }, "a refusal ends the connection with the reason of the server");
var future = await TalkAsync(Agreed(3));
Check(future is { Connecting: ProtocolVersionRejectedException, Seen.Count: 1 }, "a version this program does not know is not accepted");
var busy = await TalkAsync(new { }, errorCode: "RATE_LIMITED");
Check(busy is { Connecting: InvalidOperationException and not ProtocolVersionRejectedException, Seen.Count: 1 }, "another error may be tried again later");

foreach (var (code, needsCode) in new[] { (TwoFactorErrorCodes.StepUpPassword, false), (TwoFactorErrorCodes.StepUpCode, true) })
{
    var asked = await TalkAsync(Agreed(2), requestError: code);
    Check(asked.Sending is StepUpRequiredException ask && ask.NeedsCode == needsCode, $"{code} asks for the {(needsCode ? "code" : "password")}");
}

// ---------------------------------------------------------------------- QR code
int[] capacity = [14, 26, 42, 62, 84, 106, 122, 152, 180, 213];
for (int version = 1; version <= 10; version++)
{
    foreach (int length in new[] { version == 1 ? 1 : capacity[version - 2] + 1, capacity[version - 1] })
    {
        string text = string.Concat(Enumerable.Range(0, length).Select(i => (char)(33 + (i * 37 + version) % 90)));
        bool[,] modules = QrCode.Encode(text);
        if (modules.GetLength(0) != 17 + 4 * version || QrReader.Read(modules) != text)
            throw new InvalidOperationException($"FAIL QR code version {version} with {length} characters");
    }
}
Check(true, "QR codes of versions 1 to 10 are read back, first and last length of each");
string address = "otpauth://totp/NetCafeManager:qu%E1%BA%A3n-tr%E1%BB%8B?secret=JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP&issuer=NetCafeManager";
Check(QrReader.Read(QrCode.Encode(address)) == address, "the address of an authenticator app is read back");
try { QrCode.Encode(new string('x', 214)); throw new InvalidOperationException("FAIL too long text"); }
catch (ArgumentException) { Check(true, "a text that does not fit is refused"); }
using (System.Drawing.Bitmap picture = QrCode.Draw("A", 3))
    Check(picture.Width == (21 + 8) * 3 && picture.GetPixel(11, 11).GetBrightness() > 0.99 && picture.GetPixel(12, 12).GetBrightness() < 0.01, "the picture has the white border scanners need");
using (var updates = new UpdateTests(Check)) await updates.RunAsync();
Console.WriteLine("ClientProtocolSmoke: all passed.");
