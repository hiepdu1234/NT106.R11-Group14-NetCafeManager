using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using NetCafeManager.Shared.Networking;

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException($"FAIL: {name}");
    Console.WriteLine($"PASS: {name}");
}

static async Task ExpectAsync<T>(Func<Task> action, string name) where T : Exception
{
    try { await action(); }
    catch (T) { Console.WriteLine($"PASS: {name}"); return; }
    throw new InvalidOperationException($"FAIL: {name} (expected {typeof(T).Name})");
}

static byte[] Header(int size)
{
    var header = new byte[4];
    BinaryPrimitives.WriteInt32BigEndian(header, size);
    return header;
}

static byte[] RawFrame(string json)
{
    byte[] payload = Encoding.UTF8.GetBytes(json);
    return Header(payload.Length).Concat(payload).ToArray();
}

static async Task ReceiveRaw(byte[] bytes)
{
    using var stream = new MemoryStream(bytes);
    await FrameProtocol.ReceiveAsync(stream);
}

static NetworkMessage Make(string id, string text) => new(
    id, "DEMO_TEST", "DEMO-PC", null, JsonSerializer.SerializeToElement(new { text }));

var first = Make("legacy-1", "Xin chào – tiếng Việt");
var second = Make("legacy-2", "second");
using var output = new MemoryStream();
await FrameProtocol.SendAsync(output, first);
byte[] single = output.ToArray();
Check(BinaryPrimitives.ReadInt32BigEndian(single.AsSpan(0, 4)) == single.Length - 4,
    "Big-endian header counts UTF-8 payload bytes");
using (var split = new ChunkedStream(single, 1))
{
    var actual = await FrameProtocol.ReceiveAsync(split);
    Check(actual?.Id == first.Id && actual.Data.GetProperty("text").GetString() == "Xin chào – tiếng Việt",
        "Fragmented header and UTF-8 payload (1 byte/read)");
    Check(await FrameProtocol.ReceiveAsync(split) is null, "Clean EOF after complete frame");
}
await FrameProtocol.SendAsync(output, second);
output.Position = 0;
Check((await FrameProtocol.ReceiveAsync(output))?.Id == first.Id &&
      (await FrameProtocol.ReceiveAsync(output))?.Id == second.Id &&
      await FrameProtocol.ReceiveAsync(output) is null, "Two consecutive frames remain separate");
await ExpectAsync<EndOfStreamException>(() => ReceiveRaw(single[..2]), "Truncated header");
await ExpectAsync<EndOfStreamException>(() => ReceiveRaw(single[..^1]), "Truncated payload");
await ExpectAsync<InvalidDataException>(() => ReceiveRaw(Header(0)), "Zero payload length");
await ExpectAsync<InvalidDataException>(() => ReceiveRaw(Header(-1)), "Negative payload length");
await ExpectAsync<InvalidDataException>(() => ReceiveRaw(Header(FrameProtocol.MaxPayloadSize + 1)), "Oversized incoming frame rejected before payload read");
const string valid = "{\"id\":\"legacy\",\"type\":\"DEMO_TEST\",\"data\":null}";
string limitJson = valid.PadRight(FrameProtocol.MaxPayloadSize, ' ');
using (var exact = new MemoryStream(RawFrame(limitJson)))
{
    var result = await FrameProtocol.ReceiveAsync(exact);
    Check(result?.Id == "legacy" && result.Data.ValueKind == JsonValueKind.Null, "Exact 64 KiB payload and explicit null data accepted");
}
await ExpectAsync<InvalidDataException>(() => ReceiveRaw(RawFrame("{broken")), "Invalid JSON");
await ExpectAsync<InvalidDataException>(() => ReceiveRaw(RawFrame("null")), "Null envelope");
await ExpectAsync<InvalidDataException>(() => ReceiveRaw(RawFrame("{\"type\":\"DEMO_TEST\",\"data\":{}}")), "Missing id");
await ExpectAsync<InvalidDataException>(() => ReceiveRaw(RawFrame("{\"id\":\"legacy\",\"type\":\" \" ,\"data\":{}}")), "Blank type");
await ExpectAsync<InvalidDataException>(() => ReceiveRaw(RawFrame("{\"id\":\"legacy\",\"type\":\"DEMO_TEST\"}")), "Missing data");
using (var rejected = new MemoryStream())
{
    await ExpectAsync<InvalidDataException>(() => FrameProtocol.SendAsync(rejected, Make("large", new string('x', FrameProtocol.MaxPayloadSize))), "Oversized outgoing frame");
    Check(rejected.Length == 0, "Oversized outgoing frame writes no bytes");
    await ExpectAsync<InvalidDataException>(() => FrameProtocol.SendAsync(rejected, Make(" ", "test")), "Invalid outgoing envelope");
    Check(rejected.Length == 0, "Invalid outgoing envelope writes no bytes");
}
using (var cancelled = new CancellationTokenSource())
using (var buffer = new MemoryStream(single))
{
    cancelled.Cancel();
    await ExpectAsync<OperationCanceledException>(() => FrameProtocol.ReceiveAsync(buffer, cancelled.Token), "Receive cancellation");
    await ExpectAsync<OperationCanceledException>(() => FrameProtocol.SendAsync(buffer, first, cancelled.Token), "Send cancellation");
    Check(buffer.Position == 0, "Cancelled operation does not touch stream");
}
Console.WriteLine("FrameProtocolSmoke complete.");

// Restrict every asynchronous read to simulate TCP segmentation deterministically.
sealed class ChunkedStream(byte[] bytes, int chunkSize) : MemoryStream(bytes)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], cancellationToken);
}
