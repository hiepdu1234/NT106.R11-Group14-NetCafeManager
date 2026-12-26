using System.Reflection;

namespace NetCafeManager.Shared.Networking;

// No data, machine name, raw error/message or arbitrary peer-controlled strings.
public static class NetworkLogMetadata
{
    private static readonly HashSet<string> KnownTypes = new[] { typeof(NetworkMessageTypes), typeof(Authentication.RegistrationMessageTypes) }
        .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static))
        .Where(f => f.IsLiteral && f.FieldType == typeof(string))
        .Select(f => (string)f.GetRawConstantValue()!)
        .ToHashSet(StringComparer.Ordinal);

    public static string SafeType(string type) => KnownTypes.Contains(type) ? type : "UNKNOWN";

    public static string SafeId(string? value) => value is null ? "-" :
        Guid.TryParseExact(value, "N", out var id) || Guid.TryParseExact(value, "D", out id)
            ? id.ToString("N") : "REDACTED";

    public static string Format(NetworkMessage message) =>
        $"type={SafeType(message.Type)} " +
        $"id={SafeId(message.Id)} correlation={SafeId(message.ReplyTo)} " +
        $"success={message.IsSuccess?.ToString() ?? "-"} " +
        $"error={(message.ErrorCode is null ? "-" : ResponseMetadata.NormalizeCode(message.ErrorCode))}";
}
