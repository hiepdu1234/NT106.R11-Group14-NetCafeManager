using System.Buffers;
using System.Globalization;
using System.Net.Sockets;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace NetCafeManager.Server.Logging;

internal enum LogLevel
{
    Info,
    Warning,
    Error
}

/// <summary>One line of the log file.</summary>
internal sealed record LogEntry(
    DateTimeOffset Time,
    LogLevel Level,
    string Event,
    string? Text,
    IReadOnlyList<(string Name, object? Value)> Fields,
    Exception? Error = null)
{
    private const int MaximumText = 4_000;

    // Keeps Vietnamese readable. Line breaks and control characters are still escaped, so
    // nothing a client sends can start a line of its own.
    private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>UTF-8, with the line break.</summary>
    internal byte[] ToLine()
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var json = new Utf8JsonWriter(buffer, Options))
        {
            json.WriteStartObject();
            json.WriteString("time", Time.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture));
            json.WriteString("level", Level switch
            {
                LogLevel.Error => "ERROR",
                LogLevel.Warning => "WARNING",
                _ => "INFO"
            });
            json.WriteString("event", Event);
            foreach ((string name, object? value) in Fields)
            {
                Write(json, name, value);
            }

            Write(json, "text", Text);
            WriteError(json);
            json.WriteEndObject();
        }

        buffer.Write("\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    // Never the message of the exception: it can hold what a customer typed or a connection
    // string. The types, the error numbers and the place say enough to find the fault.
    private void WriteError(Utf8JsonWriter json)
    {
        if (Error is null)
        {
            return;
        }

        var types = new List<string>();
        int? sqlError = null;
        SocketError? socketError = null;
        for (Exception? error = Error; error is not null && types.Count < 5; error = error.InnerException)
        {
            types.Add(error.GetType().Name);
            sqlError ??= (error as SqlException)?.Number;
            socketError ??= (error as SocketException)?.SocketErrorCode;
        }

        Write(json, "exception", string.Join(" > ", types));
        Write(json, "sqlError", sqlError);
        Write(json, "socketError", socketError);
        Write(json, "stack", Error.StackTrace);
    }

    private static void Write(Utf8JsonWriter json, string name, object? value)
    {
        switch (value)
        {
            case null:
                break;
            case bool flag:
                json.WriteBoolean(name, flag);
                break;
            case int or long:
                json.WriteNumber(name, Convert.ToInt64(value, CultureInfo.InvariantCulture));
                break;
            case double number:
                json.WriteNumber(name, Math.Round(number, 1));
                break;
            default:
                string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                json.WriteString(name, text.Length > MaximumText ? text[..MaximumText] : text);
                break;
        }
    }
}
