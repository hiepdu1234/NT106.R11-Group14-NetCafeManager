
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetCafeManager.Shared.Networking;

public sealed record NetworkMessage(
    [property: JsonPropertyName("id")]
    string Id,

    [property: JsonPropertyName("type")]
    string Type,

    [property: JsonPropertyName("machineId")]
    string? MachineId,

    [property: JsonPropertyName("replyTo")]
    string? ReplyTo,

    [property: JsonPropertyName("data")]
    JsonElement Data
)
{
    /// <summary>Null on a greeting and on messages from before versions existed.</summary>
    [JsonPropertyName("protocolVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ProtocolVersion { get; init; }

    // Nullable during the migration: old messages do not contain these fields.
    [JsonPropertyName("sentAtUtc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SentAtUtc { get; init; }

    [JsonPropertyName("isSuccess")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsSuccess { get; init; }

    [JsonPropertyName("errorCode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; init; }

    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }
}
