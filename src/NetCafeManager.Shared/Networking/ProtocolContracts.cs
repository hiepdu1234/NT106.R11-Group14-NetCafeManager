using System.Reflection;

namespace NetCafeManager.Shared.Networking;

/// <summary>
/// Version 1 stands for every program from before messages had a version. Raise
/// <see cref="Current"/> when a message changes so that the other side would misread it, and
/// <see cref="Minimum"/> when the old form is no longer understood.
/// </summary>
public static class ProtocolVersions
{
    public const int Unversioned = 1;
    public const int Current = 2;
    public const int Minimum = 1;

    /// <summary>The highest version both sides understand, or null when there is none.</summary>
    public static int? Agree(int otherMinimum, int otherMaximum)
    {
        int version = Math.Min(otherMaximum, Current);
        return version >= Math.Max(otherMinimum, Minimum) ? version : null;
    }

    /// <summary>The version of a program as shown to people, for example 1.1.0.</summary>
    public static string OfProgram(Assembly program) =>
        program.GetName().Version?.ToString(3) ?? "0.0.0";
}

/// <summary>
/// What a program can do beyond its protocol version. The server uses it to answer an old
/// client with "update the program" instead of a request that client cannot understand.
/// </summary>
public static class ProtocolCapabilities
{
    /// <summary>Can ask for the code of the second login step.</summary>
    public const string TwoFactorLogin = "two-factor-login";

    /// <summary>Can confirm who is at the keyboard before a dangerous command.</summary>
    public const string StepUp = "step-up";

    /// <summary>Can install a signed package of itself and go back when that fails.</summary>
    public const string SignedUpdate = "signed-update";

    public static readonly IReadOnlyList<string> All = [TwoFactorLogin, StepUp, SignedUpdate];
}

/// <summary>The first message of a connection, before the machine proves its key.</summary>
public sealed record ProtocolHelloRequest(
    int MinimumVersion,
    int MaximumVersion,
    string? ProgramVersion,
    IReadOnlyList<string>? Capabilities);

/// <param name="Version">To be written on every later message of the connection.</param>
public sealed record ProtocolHelloResponse(
    bool IsSuccess,
    string? ErrorCode,
    string Message,
    int Version,
    int MinimumVersion,
    int MaximumVersion,
    string ProgramVersion,
    IReadOnlyList<string> Capabilities);
