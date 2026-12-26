using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Networking;

static NetworkMessage Request() => new(Guid.NewGuid().ToString("N"), "SMOKE", "LOCAL", null, JsonSerializer.SerializeToElement(new { }));
static NetworkMessage Reply(NetworkMessage request, bool wrong = false) => new(Guid.NewGuid().ToString("N"), NetworkMessageTypes.CommandResult, request.MachineId, wrong ? "wrong" : request.Id, request.Data);
static void Check(bool value, string name) { if (!value) throw new Exception(name); Console.WriteLine("PASS: " + name); }
static async Task Expect<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(40));
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;
await using (var client = new TcpClientAgent(queueTimeout: TimeSpan.FromMilliseconds(200), requestTimeout: TimeSpan.FromSeconds(5)))
{
    var accepted = listener.AcceptTcpClientAsync(guard.Token).AsTask();
    await client.ConnectAsync("127.0.0.1", port, guard.Token);
    using var peer = await accepted;
    using var stream = peer.GetStream();
    var first = client.SendRequestAsync(Request(), guard.Token);
    var seen = await FrameProtocol.ReceiveAsync(stream, guard.Token) ?? throw new Exception("Missing request");
    await Expect<TimeoutException>(() => client.SendRequestAsync(Request(), guard.Token));
    Check(!client.HasTransportFailed, "Queue timeout does not poison stream");
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    await Expect<OperationCanceledException>(() => client.SendRequestAsync(Request(), cancelled.Token));
    Check(!client.HasTransportFailed, "Queued cancellation preserves connection");
    await FrameProtocol.SendAsync(stream, Reply(seen), guard.Token);
    Check((await first).ReplyTo == seen.Id, "Original request completes");
    var second = client.SendRequestAsync(Request(), guard.Token);
    var next = await FrameProtocol.ReceiveAsync(stream, guard.Token) ?? throw new Exception("Missing second request");
    await FrameProtocol.SendAsync(stream, Reply(next, true), guard.Token);
    await Expect<InvalidDataException>(() => second);
    Check(client.HasTransportFailed, "Wrong correlation closes transport");
    await Expect<IOException>(() => client.SendRequestAsync(Request(), guard.Token));
}
await using (var client = new TcpClientAgent(requestTimeout: TimeSpan.FromMilliseconds(500)))
{
    var accepted = listener.AcceptTcpClientAsync(guard.Token).AsTask();
    await client.ConnectAsync("127.0.0.1", port, guard.Token);
    using var peer = await accepted;
    // Local peer intentionally never replies to one synthetic request.
    await Expect<RequestTransportTimeoutException>(() => client.SendRequestAsync(Request(), guard.Token));
    Check(client.HasTransportFailed, "In-flight deadline invalidates stream");
}
await using (var client = new TcpClientAgent())
{
    // A database stall on a PC short of memory: the reply is late, but it comes.
    var accepted = listener.AcceptTcpClientAsync(guard.Token).AsTask();
    await client.ConnectAsync("127.0.0.1", port, guard.Token);
    using var peer = await accepted;
    using var stream = peer.GetStream();
    var slow = client.SendRequestAsync(Request(), guard.Token);
    var waiting = client.SendRequestAsync(Request(), guard.Token);
    var seen = await FrameProtocol.ReceiveAsync(stream, guard.Token) ?? throw new Exception("Missing slow request");
    await Task.Delay(TimeSpan.FromSeconds(12), guard.Token);
    await FrameProtocol.SendAsync(stream, Reply(seen), guard.Token);
    Check((await slow).ReplyTo == seen.Id && !client.HasTransportFailed, "Reply after 12 seconds keeps the connection");
    var next = await FrameProtocol.ReceiveAsync(stream, guard.Token) ?? throw new Exception("Missing waiting request");
    await FrameProtocol.SendAsync(stream, Reply(next), guard.Token);
    Check((await waiting).ReplyTo == next.Id, "Request queued behind the slow one is sent");
}
Check(ClientTimeouts.Queue > ClientTimeouts.OtpReply && ClientTimeouts.OtpReply > ClientTimeouts.Reply &&
    ClientTimeouts.UserAction >= ClientTimeouts.Queue + ClientTimeouts.Reply &&
    ClientTimeouts.ConnectAndVerify >= ClientTimeouts.Connect + ClientTimeouts.Reply, "Outer limits outlast the inner ones");
Console.WriteLine("RequestTimeoutSmoke complete.");
