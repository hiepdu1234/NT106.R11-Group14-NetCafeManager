using System.Globalization;
using NetCafeManager.Server.Logging;
using NetCafeManager.Shared.Operations;

namespace NetCafeManager.Server.Operations;

/// <summary>
/// The finished backups of one database in one directory. A backup gets its final name only
/// after it passed every check, so each file with such a name is a good one. Files with other
/// names, for example copies made by hand, are never listed and never deleted.
/// </summary>
internal sealed class BackupStore(string directory, string databaseName)
{
    /// <summary>Kept however old they are.</summary>
    internal const int AlwaysKept = 3;
    private const string TimeFormat = "yyyyMMdd-HHmmss";

    private readonly string _prefix = SafeName(databaseName) + "_";

    /// <summary>Overwritten by every attempt; stays behind only when an attempt failed.</summary>
    internal string UnfinishedPath => Path.Combine(directory, _prefix + "dang-tao.bak");

    /// <summary>Newest first.</summary>
    internal IReadOnlyList<BackupFile> List()
    {
        try
        {
            return [.. new DirectoryInfo(directory)
                .EnumerateFiles(_prefix + "*.bak")
                .Select(file => TimeOf(file.Name) is { } time
                    ? new BackupFile(file.Name, time, file.Length)
                    : null)
                .OfType<BackupFile>()
                .OrderByDescending(file => file.CreatedAt)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not created yet, or a disk that was taken out.
            return [];
        }
    }

    internal BackupFile Accept(DateTimeOffset now)
    {
        var target = new FileInfo(Path.Combine(
            directory,
            _prefix + now.ToLocalTime().ToString(TimeFormat, CultureInfo.InvariantCulture) + ".bak"));
        File.Move(UnfinishedPath, target.FullName);
        target.Refresh();
        return new BackupFile(target.Name, now, target.Length);
    }

    /// <summary>Returns how many files were deleted.</summary>
    internal int DeleteOlderThan(DateTimeOffset limit)
    {
        int deleted = 0;
        foreach (BackupFile file in List().Skip(AlwaysKept).Where(file => file.CreatedAt < limit))
        {
            try
            {
                File.Delete(Path.Combine(directory, file.Name));
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use, for example being copied. The next backup tries again.
                ServerLog.Warning(
                    "OLD_BACKUP_NOT_DELETED",
                    $"Khong xoa duoc ban sao luu cu: {ex.GetType().Name}",
                    ("file", file.Name));
            }
        }

        return deleted;
    }

    private DateTimeOffset? TimeOf(string fileName)
    {
        string text = Path.GetFileNameWithoutExtension(fileName);
        return text.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase) &&
               DateTime.TryParseExact(
                   text[_prefix.Length..],
                   TimeFormat,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeLocal,
                   out DateTime time)
            ? new DateTimeOffset(time)
            : null;
    }

    private static string SafeName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return new string([.. name.Select(letter => invalid.Contains(letter) ? '_' : letter)]);
    }
}
