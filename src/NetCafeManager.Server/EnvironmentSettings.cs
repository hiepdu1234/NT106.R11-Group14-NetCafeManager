using System.Globalization;

namespace NetCafeManager.Server;

/// <summary>Optional settings from environment variables. A wrong value stops the server at once.</summary>
internal static class EnvironmentSettings
{
    /// <summary>Null when it is not set.</summary>
    internal static string? FullPath(string name)
    {
        string? path = Environment.GetEnvironmentVariable(name)?.Trim();
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        return Path.IsPathFullyQualified(path)
            ? path
            : throw new InvalidOperationException($"{name} phải là đường dẫn đầy đủ.");
    }

    internal static int WholeNumber(string name, int fallback, int minimum, int maximum)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int value) &&
               value >= minimum && value <= maximum
            ? value
            : throw new InvalidOperationException($"{name} phải nằm trong khoảng {minimum}-{maximum}.");
    }
}
