using System.Collections.Frozen;
using System.Text.Json;
using NetCafeManager.Server.Logging;
using NetCafeManager.Shared.Networking;

namespace NetCafeManager.Server.Networking;

/// <summary>
/// Agrees on a protocol version at the start of a connection and refuses every later message
/// of another version before anything reads its content.
/// </summary>
internal static class ProtocolGuard
{
    internal const string UnsupportedCode = "PROTOCOL_VERSION_UNSUPPORTED";
    private const int MaxProgramVersionLength = 32;
    private const int MaxCapabilities = 32;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Returns the answer to a greeting, a refusal, or null to go on.</summary>
    internal static NetworkMessage? Check(NetworkMessage request, TcpConnectionContext context)
    {
        if (request.Type == NetworkMessageTypes.ProtocolHello)
        {
            return Greet(request, context);
        }

        int version = request.ProtocolVersion ?? ProtocolVersions.Unversioned;
        bool accepted = context.ProtocolVersion is { } agreed
            ? version == agreed
            : version is >= ProtocolVersions.Minimum and <= ProtocolVersions.Current;
        return accepted
            ? null
            : NetworkResponseFactory.Error(request, UnsupportedCode, Describe());
    }

    private static NetworkMessage Greet(NetworkMessage request, TcpConnectionContext context)
    {
        if (context.ProtocolVersion is not null)
        {
            return NetworkResponseFactory.Error(
                request,
                "PROTOCOL_ALREADY_AGREED",
                "Kết nối này đã thống nhất phiên bản giao thức.");
        }

        ProtocolHelloRequest? hello;
        try
        {
            hello = request.Data.Deserialize<ProtocolHelloRequest>(JsonOptions);
        }
        catch (JsonException)
        {
            hello = null;
        }

        if (hello is null || hello.MinimumVersion < 1 || hello.MaximumVersion < hello.MinimumVersion)
        {
            return NetworkResponseFactory.Error(
                request,
                "PROTOCOL_INVALID_REQUEST",
                "Dữ liệu thống nhất phiên bản không hợp lệ.");
        }

        int? version = ProtocolVersions.Agree(hello.MinimumVersion, hello.MaximumVersion);
        context.ProtocolVersion = version;
        context.ProgramVersion = CleanProgramVersion(hello.ProgramVersion);
        context.Capabilities = (hello.Capabilities ?? [])
            .Take(MaxCapabilities)
            .Intersect(ProtocolCapabilities.All, StringComparer.Ordinal)
            .ToFrozenSet(StringComparer.Ordinal);
        ServerLog.Write(
            version is null ? LogLevel.Warning : LogLevel.Info,
            "PROTOCOL",
            $"Giao thuc: may khach {hello.MinimumVersion}-{hello.MaximumVersion}, phan mem " +
            $"{context.ProgramVersion ?? "khong ro"}, chon {version?.ToString() ?? "khong co"}.",
            null,
            ("client", context.ProgramVersion),
            ("version", version));
        return NetworkResponseFactory.Result(request, new ProtocolHelloResponse(
            version is not null,
            version is null ? UnsupportedCode : null,
            version is null ? Describe() : "Đã thống nhất phiên bản giao thức.",
            version ?? 0,
            ProtocolVersions.Minimum,
            ProtocolVersions.Current,
            ProtocolVersions.OfProgram(typeof(ProtocolGuard).Assembly),
            ProtocolCapabilities.All));
    }

    private static string Describe() =>
        "Phần mềm trên máy này không cùng phiên bản giao thức với Server " +
        $"(Server hiểu {ProtocolVersions.Minimum} đến {ProtocolVersions.Current}). " +
        "Hãy cài bản máy khách đi cùng Server.";

    // It is shown to the administrator and written to the log, and it comes from outside.
    private static string? CleanProgramVersion(string? version) =>
        version is { Length: > 0 and <= MaxProgramVersionLength } &&
        version.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '.' or '-' or '+')
            ? version
            : null;
}
