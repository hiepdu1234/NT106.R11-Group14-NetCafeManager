using System.Text.Json;
using NetCafeManager.Shared.Networking;

static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException($"FAIL: {name}");
    Console.WriteLine($"PASS: {name}");
}

const string legacy = """
    {"id":"old-001","type":"DEMO_TEST","machineId":"DEMO-PC","replyTo":null,"data":{}}
    """;
NetworkMessage old = JsonSerializer.Deserialize<NetworkMessage>(legacy)
    ?? throw new InvalidDataException("Missing legacy envelope");
Check(old.Id == "old-001" && old.Type == "DEMO_TEST" && old.ReplyTo is null,
    "Legacy JSON names");
Check(old.SentAtUtc is null && old.IsSuccess is null && old.ErrorCode is null && old.Message is null,
    "Missing metadata remains unknown");
var (id, type, machineId, replyTo, data) = old;
Check(id == old.Id && type == old.Type && machineId == old.MachineId && replyTo is null
    && data.ValueKind == JsonValueKind.Object, "Legacy constructor and deconstruction");

var request = new NetworkMessage(Guid.NewGuid().ToString("N"), "DEMO_TEST", "DEMO-PC", null,
    JsonSerializer.SerializeToElement(new { }));
using var stream = new MemoryStream();
DateTimeOffset before = DateTimeOffset.UtcNow;
await FrameProtocol.SendAsync(stream, request);
DateTimeOffset after = DateTimeOffset.UtcNow;
stream.Position = 0;
NetworkMessage received = await FrameProtocol.ReceiveAsync(stream)
    ?? throw new InvalidDataException("Missing request frame");
Check(received.SentAtUtc is { } stamp && stamp.Offset == TimeSpan.Zero && stamp >= before && stamp <= after,
    "Outgoing frame stamped in UTC");
Check(received.Id == request.Id && received.IsSuccess is null && request.SentAtUtc is null,
    "Request identity and absent result preserved");
using (var json = JsonDocument.Parse(JsonSerializer.Serialize(received)))
{
    var obj = json.RootElement;
    Check(obj.TryGetProperty("id", out _) && obj.TryGetProperty("type", out _)
        && obj.TryGetProperty("replyTo", out _) && obj.TryGetProperty("sentAtUtc", out _)
        && !obj.TryGetProperty("messageId", out _) && !obj.TryGetProperty("isSuccess", out _),
        "Wire names unchanged; optional null fields omitted");
}

var response = new NetworkMessage(Guid.NewGuid().ToString("N"), "DEMO_RESULT", request.MachineId,
    request.Id, JsonSerializer.SerializeToElement<object?>(null))
{
    SentAtUtc = DateTimeOffset.UtcNow,
    IsSuccess = false,
    ErrorCode = "INVALID_REQUEST",
    Message = "Demo error"
};
using var responseStream = new MemoryStream();
await FrameProtocol.SendAsync(responseStream, response);
responseStream.Position = 0;
NetworkMessage result = await FrameProtocol.ReceiveAsync(responseStream)
    ?? throw new InvalidDataException("Missing response frame");
Check(result.ReplyTo == request.Id && result.Id != request.Id, "Correlation preserved");
Check(result.IsSuccess == false && result.ErrorCode == "INVALID_REQUEST" && result.Message == "Demo error"
    && result.Data.ValueKind == JsonValueKind.Null, "False status and error metadata round trip");
Check(result.SentAtUtc == response.SentAtUtc, "Explicit timestamp preserved");
Console.WriteLine("ProtocolEnvelopeSmoke complete.");
