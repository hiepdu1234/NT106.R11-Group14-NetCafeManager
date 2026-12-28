using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace NetCafeManager.Server.Logging;

/// <summary>Null when the last write worked.</summary>
internal sealed record LogFileStatus(string Directory, int KeepDays, long Bytes, string? Problem, DateTimeOffset? LastDroppedAt);

/// <summary>
/// Writes the log as one JSON object per line, one file per day. Whoever logs never waits for
/// the disk and never sees its errors: lines wait in memory while it cannot be written.
/// </summary>
internal sealed partial class LogFile : IAsyncDisposable
{
    private const int LinesAtOnce = 500;
    private const int FilesTried = 20;
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LinuxWouldBlock = 11;
    private static readonly TimeSpan LastWritesFor = TimeSpan.FromSeconds(3);

    private readonly LogOptions _options;
    private readonly string _directory;
    private readonly TimeProvider _clock;
    private readonly Channel<LogEntry> _waiting;
    private readonly CancellationTokenSource _giveUp = new();
    private readonly Task _writing;
    private FileStream? _file;
    private FileStream? _lock;
    private DateOnly _day;
    private volatile string? _problem;
    private readonly object _countSync = new();
    private long _countedMinute;
    private int _linesThisMinute;
    private int _dropped;
    private long _lastDroppedTicks;

    internal LogFile(LogOptions options, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _directory = options.Directory ?? throw new ArgumentException("A directory is needed.", nameof(options));
        _clock = clock ?? TimeProvider.System;
        _waiting = Channel.CreateBounded<LogEntry>(
            new BoundedChannelOptions(options.QueueLength) { SingleReader = true });
        _writing = Task.Run(WriteWaitingAsync);
    }

    internal DateTimeOffset Now => _clock.GetLocalNow();

    internal void Add(LogEntry entry)
    {
        if ((IsFlood() && entry.Level != LogLevel.Error) || !_waiting.Writer.TryWrite(entry))
        {
            Interlocked.Increment(ref _dropped);
            Interlocked.Exchange(ref _lastDroppedTicks, _clock.GetUtcNow().UtcTicks);
        }
    }

    private bool IsFlood()
    {
        long minute = _clock.GetUtcNow().ToUnixTimeSeconds() / 60;
        lock (_countSync)
        {
            if (minute != _countedMinute)
            {
                _countedMinute = minute;
                _linesThisMinute = 0;
            }

            return ++_linesThisMinute > _options.MaximumLinesPerMinute;
        }
    }

    internal LogFileStatus GetStatus()
    {
        long dropped = Interlocked.Read(ref _lastDroppedTicks);
        return new LogFileStatus(
            _directory,
            _options.KeepDays,
            List().Sum(file => file.Length),
            _problem,
            dropped == 0 ? null : new DateTimeOffset(dropped, TimeSpan.Zero));
    }

    /// <summary>Writes what is still waiting, unless the disk does not take it.</summary>
    public async ValueTask DisposeAsync()
    {
        _waiting.Writer.TryComplete();
        await Task.WhenAny(_writing, Task.Delay(LastWritesFor));
        await _giveUp.CancelAsync();
        await _writing;
    }

    private async Task WriteWaitingAsync()
    {
        var lines = new List<byte[]>(LinesAtOnce);
        try
        {
            while (await _waiting.Reader.WaitToReadAsync())
            {
                while (lines.Count < LinesAtOnce && _waiting.Reader.TryRead(out LogEntry? entry))
                {
                    lines.Add(ToLine(entry));
                }

                int dropped = Interlocked.Exchange(ref _dropped, 0);
                if (dropped > 0)
                {
                    lines.Add(new LogEntry(Now, LogLevel.Warning, "LOG_LINES_DROPPED", null, [("count", dropped)]).ToLine());
                }

                while (!TryWrite(lines))
                {
                    await Task.Delay(_options.RetryAfter, _clock, _giveUp.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Closing while the disk does not take anything.
        }
        finally
        {
            Close();
        }
    }

    private static byte[] ToLine(LogEntry entry)
    {
        try
        {
            return entry.ToLine();
        }
        catch (ArgumentException)
        {
            // Text that is no valid Unicode. That something happened is still worth a line.
            return (entry with { Text = null, Fields = [], Error = null }).ToLine();
        }
    }

    /// <summary>Removes from the list what was written.</summary>
    private bool TryWrite(List<byte[]> lines)
    {
        int written = 0;
        try
        {
            foreach (byte[] line in lines)
            {
                FileForNextLine().Write(line);
                written++;
            }

            _problem = null;
            return true;
        }
        catch (Exception ex)
        {
            // Whatever it is, it must be shown and tried again; nobody else would notice.
            _problem = ex switch
            {
                UnauthorizedAccessException => "Server không có quyền ghi vào thư mục",
                DirectoryNotFoundException or DriveNotFoundException => "không tìm thấy thư mục hoặc ổ đĩa",
                IOException => "ổ đĩa đầy hoặc lỗi ghi",
                _ => ex.GetType().Name
            };
            Close();
            return false;
        }
        finally
        {
            lines.RemoveRange(0, written);
        }
    }

    private FileStream FileForNextLine()
    {
        DateOnly today = DateOnly.FromDateTime(Now.DateTime);
        if (_file is not null && (_day != today || _file.Position >= _options.MaximumFileBytes))
        {
            Close();
        }

        if (_file is null)
        {
            Directory.CreateDirectory(_directory);
            _file = Open(today);
            _day = today;
            DeleteOld(today);
        }

        return _file;
    }

    private FileStream Open(DateOnly day)
    {
        int first = List().Where(file => file.Day == day).Select(file => file.Part).DefaultIfEmpty(1).Max();
        for (int part = first; ; part++)
        {
            string path = Path.Combine(_directory, Name(day, part));
            FileStream file;
            try
            {
                _lock = Lock(path);
                // Unbuffered: after each line the file is complete, also when the window is closed.
                file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
            }
            catch (IOException ex) when (ex.HResult is SharingViolation or LinuxWouldBlock && part < first + FilesTried)
            {
                // Another server writes there.
                continue;
            }

            if (file.Length >= _options.MaximumFileBytes)
            {
                file.Dispose();
                _lock?.Dispose();
                continue;
            }

            EndUnfinishedLine(file);
            return file;
        }
    }

    // Windows keeps a second writer out by itself. Linux lets it write over the lines of the
    // first, so there a file next to the log says that it is taken.
    private static FileStream? Lock(string path) => OperatingSystem.IsWindows()
        ? null
        : new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.DeleteOnClose);

    // Left by a computer that was switched off, or by a disk that got full in the middle.
    private static void EndUnfinishedLine(FileStream file)
    {
        if (file.Length > 0)
        {
            file.Seek(-1, SeekOrigin.End);
            if (file.ReadByte() != '\n')
            {
                file.Write("\n"u8);
            }
        }
    }

    private void Close()
    {
        try
        {
            _file?.Dispose();
        }
        catch (IOException)
        {
            // Nothing is buffered, so nothing is lost.
        }

        _file = null;
        _lock?.Dispose();
        _lock = null;
    }

    private void DeleteOld(DateOnly today)
    {
        // Newest first; the first one is being written.
        long total = 0;
        foreach (var file in List().OrderByDescending(file => (file.Day, file.Part)))
        {
            total += file.Length;
            bool current = file.Path == _file!.Name;
            if (!current && (file.Day <= today.AddDays(-_options.KeepDays) || total > _options.MaximumTotalBytes))
            {
                try
                {
                    File.Delete(file.Path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Open in another program. Tried again with the next file.
                }
            }
        }
    }

    // Files with other names are never counted and never deleted.
    private List<(string Path, DateOnly Day, int Part, long Length)> List()
    {
        var files = new List<(string, DateOnly, int, long)>();
        try
        {
            foreach (FileInfo file in new DirectoryInfo(_directory).EnumerateFiles("server-*.jsonl"))
            {
                Match name = OwnName().Match(file.Name);
                if (name.Success && DateOnly.TryParseExact(
                        name.Groups["day"].ValueSpan, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
                {
                    int part = name.Groups["part"].Success
                        ? int.Parse(name.Groups["part"].ValueSpan, CultureInfo.InvariantCulture)
                        : 1;
                    // The size in the directory is an old one while the file is open.
                    file.Refresh();
                    files.Add((file.FullName, day, part, file.Exists ? file.Length : 0));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Not created yet, or a disk that was taken out. Writing tells the reason.
        }

        return files;
    }

    private static string Name(DateOnly day, int part) =>
        $"server-{day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}{(part == 1 ? "" : $"-{part}")}.jsonl";

    [GeneratedRegex(@"^server-(?<day>\d{8})(-(?<part>\d{1,6}))?\.jsonl$", RegexOptions.CultureInvariant)]
    private static partial Regex OwnName();
}
