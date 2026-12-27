using NetCafeManager.Server.Networking;

namespace NetCafeManager.Server.Logging;

/// <summary>
/// What happens on the server, told twice: a line for the person at the console and, when a
/// directory is configured, a line of the log file that can be searched later.
/// Never pass a password, code, token, key, connection string or the setup code, and no
/// text or name that a client sent.
/// </summary>
internal static class ServerLog
{
    private static readonly AsyncLocal<LogScope?> CurrentScope = new();
    private static volatile LogFile? _file;

    /// <summary>One for the whole process, like the console.</summary>
    internal static LogFile? File
    {
        get => _file;
        set => _file = value;
    }

    /// <summary>
    /// The connection and request that this code, and everything it awaits, works for. Every
    /// line written meanwhile says so by itself.
    /// </summary>
    internal static LogScope? Scope
    {
        get => CurrentScope.Value;
        set => CurrentScope.Value = value;
    }

    internal static void Info(string name, string text, params (string Name, object? Value)[] fields) =>
        Write(LogLevel.Info, name, text, null, fields);

    internal static void Warning(string name, string text, params (string Name, object? Value)[] fields) =>
        Write(LogLevel.Warning, name, text, null, fields);

    /// <summary>Something that should not happen, with the place where it did.</summary>
    internal static void Error(string name, string text, Exception error, params (string Name, object? Value)[] fields) =>
        Write(LogLevel.Error, name, text, error, fields);

    internal static void Write(
        LogLevel level,
        string name,
        string text,
        Exception? error,
        params (string Name, object? Value)[] fields)
    {
        Console.WriteLine(text);
        ToFile(level, name, text, error, fields);
    }

    /// <summary>For what would only fill the console.</summary>
    internal static void ToFile(
        LogLevel level,
        string name,
        string? text,
        Exception? error,
        params (string Name, object? Value)[] fields)
    {
        if (_file is { } file)
        {
            file.Add(new LogEntry(file.Now, level, name, text, [.. Scope?.Describe() ?? [], .. fields], error));
        }
    }
}

internal sealed record LogScope(long Connection, TcpConnectionContext Context, string? RequestId = null, string? RequestType = null)
{
    // The machine is the one that proved its key, never the name a message claims. Of the
    // person only the role: who did what is in the audit of the database.
    internal (string Name, object? Value)[] Describe() =>
    [
        ("connection", Connection),
        ("machine", Context.VerifiedMachine?.MachineName),
        ("role", Context.User?.Role.ToString()),
        ("request", RequestId),
        ("type", RequestType)
    ];
}
