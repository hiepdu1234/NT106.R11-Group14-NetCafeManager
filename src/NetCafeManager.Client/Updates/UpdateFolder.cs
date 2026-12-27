using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.Client.Updates;

/// <summary>
/// The installed versions of one machine, each in its own folder next to its settings. Nothing
/// is ever written over a version that works, so going back is only a matter of which one is
/// started. Only one process at a time may change anything here.
/// </summary>
internal sealed class UpdateFolder : IDisposable
{
    internal const string ProgramFile = "NetCafeManager.Client.exe";
    private const string LibraryFile = "NetCafeManager.Client.dll";
    private const int MaxEntries = 5000;
    private const long SpareBytes = 100L * 1024 * 1024;
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int DiskFull = unchecked((int)0x80070070);
    private const int HandleDiskFull = unchecked((int)0x80070027);
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _root;
    private readonly string _versions;
    private readonly string _downloads;
    private readonly string _memoryFile;
    private readonly string _programDirectory;
    private FileStream? _lock;

    internal UpdateFolder(string settingsDirectory, string programDirectory, Version running)
    {
        _root = Path.Combine(Path.GetFullPath(settingsDirectory), "updates");
        _versions = Path.Combine(_root, "versions");
        _downloads = Path.Combine(_root, "download");
        _memoryFile = Path.Combine(_root, "state.json");
        _programDirectory = Path.GetFullPath(programDirectory);
        Running = running;
        IsInstalledHere = _programDirectory.StartsWith(
            _versions + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    internal static UpdateFolder ForThisProgram() => new(
        DesktopSettings.SettingsDirectory,
        AppContext.BaseDirectory,
        typeof(UpdateFolder).Assembly.GetName().Version is { } version
            ? new Version(version.Major, version.Minor, version.Build)
            : new Version(0, 0, 0));

    internal Version Running { get; }

    /// <summary>False for the program that was copied to the machine by hand.</summary>
    internal bool IsInstalledHere { get; }

    internal UpdateMemory Memory { get; private set; } = new();

    internal Version Minimum =>
        UpdateVersions.TryParse(Memory.MinimumVersion) ?? UpdateVersions.FirstWithUpdates;

    /// <summary>
    /// False while another process of this machine has the folder: a second window, or the old
    /// program that is just closing. Settles what an earlier process left unfinished.
    /// </summary>
    /// <exception cref="UpdateRejectedException"/>
    internal bool TryOpen()
    {
        if (_lock is not null)
        {
            return true;
        }

        return Guard(() =>
        {
            Directory.CreateDirectory(_root);
            try
            {
                _lock = new FileStream(
                    Path.Combine(_root, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (ex.HResult == SharingViolation)
            {
                return false;
            }

            try
            {
                Settle();
                return true;
            }
            catch
            {
                Dispose();
                throw;
            }
        });
    }

    private void Settle()
    {
        Memory = Read();
        string running = Running.ToString();
        if (!IsInstalledHere && Memory.BaseVersion != running)
        {
            Save(new UpdateMemory(running, MinimumVersion: Memory.MinimumVersion, Outcome: Memory.Outcome));
        }

        if (Memory.Trial is { } trial)
        {
            // The old program is gone, or it would still hold the lock. Whoever is here
            // has reached the server, so the new program has proved itself after all.
            if (IsInstalledHere && trial.To.Version == running)
            {
                Commit();
            }
            else
            {
                RollBack(UpdateErrors.Interrupted);
            }
        }

        DeleteOldVersions();
    }

    /// <summary>For the start of the program: reads without the lock and changes nothing.</summary>
    internal string? FindProgramToStart()
    {
        if (IsInstalledHere)
        {
            return null;
        }

        UpdateMemory memory = Read();
        return memory.BaseVersion == Running.ToString() && memory.Current?.Version != Running.ToString()
            ? ProgramOf(memory.Current)
            : null;
    }

    /// <summary>The program of a version that is on this machine, or null.</summary>
    internal string? FindInstalled(InstalledVersion version) =>
        version == Memory.Current || version == Memory.Previous || version == Memory.Prepared
            ? ProgramOf(version)
            : null;

    /// <summary>The file that collects the pieces of this package; others are thrown away.</summary>
    internal FileStream OpenDownload(UpdateManifest manifest) => Guard(() =>
    {
        string path = DownloadFile(manifest);
        Directory.CreateDirectory(_downloads);
        foreach (string other in Directory.EnumerateFiles(_downloads).Where(file => file != path))
        {
            File.Delete(other);
        }

        var file = new FileStream(
            path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous);
        if (file.Length > manifest.PackageBytes)
        {
            file.SetLength(0);
        }

        file.Position = file.Length;
        long needed = manifest.PackageBytes - file.Length + manifest.InstalledBytes + SpareBytes;
        if (new DriveInfo(Path.GetPathRoot(_root)!).AvailableFreeSpace < needed)
        {
            file.Dispose();
            throw new UpdateRejectedException(UpdateErrors.DiskFull);
        }

        return file;
    });

    internal void DiscardDownloads()
    {
        try
        {
            if (Directory.Exists(_downloads))
            {
                Directory.Delete(_downloads, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again the next time.
        }
    }

    /// <summary>Checks the downloaded package against its signed manifest and unpacks it.</summary>
    /// <exception cref="UpdateRejectedException"/>
    internal void Unpack(UpdateManifest manifest, CancellationToken cancellationToken) => Guard(() =>
    {
        string target = Path.Combine(_versions, manifest.Version);
        string temporary = target + ".tmp";
        try
        {
            // One handle for the check and for the use, so that the file cannot change between.
            using (var package = new FileStream(
                       DownloadFile(manifest), FileMode.Open, FileAccess.Read, FileShare.None, 1 << 20))
            {
                if (package.Length != manifest.PackageBytes ||
                    Convert.ToHexString(SHA256.HashData(package)) != manifest.PackageSha256)
                {
                    throw new UpdateRejectedException(UpdateErrors.BadHash);
                }

                package.Position = 0;
                DeleteDirectory(temporary);
                Extract(package, temporary, manifest.InstalledBytes, cancellationToken);
            }

            string library = Path.Combine(temporary, LibraryFile);
            if (!File.Exists(Path.Combine(temporary, ProgramFile)) ||
                !File.Exists(Path.Combine(temporary, UpdateSignature.PublicKeyFileName)) ||
                !File.Exists(library) ||
                AssemblyName.GetAssemblyName(library).Version?.ToString(3) != manifest.Version)
            {
                throw new UpdateRejectedException(UpdateErrors.BadPackage);
            }

            DeleteDirectory(target);
            Rename(temporary, target);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadImageFormatException)
        {
            DiscardDownloads();
            throw new UpdateRejectedException(UpdateErrors.BadPackage);
        }
        catch (UpdateRejectedException)
        {
            DiscardDownloads();
            throw;
        }
        finally
        {
            TryDeleteDirectory(temporary);
        }

        DiscardDownloads();
        var version = new InstalledVersion(manifest.Version, manifest.PackageSha256);
        Save(Memory with
        {
            Prepared = version,
            // The folder of the same number has just been replaced.
            Current = Memory.Current?.Version == manifest.Version ? null : Memory.Current,
            Previous = Memory.Previous?.Version == manifest.Version ? null : Memory.Previous
        });
        return true;
    });

    internal void BeginTrial(UpdateOffer offer, UpdateManifest manifest) => Guard(() =>
    {
        Save(Memory with
        {
            Trial = new UpdateTrial(
                offer.RolloutId,
                new InstalledVersion(manifest.Version, manifest.PackageSha256),
                IsInstalledHere && Memory.Current?.Version == Running.ToString() ? Memory.Current : null,
                manifest.MinimumVersion)
        });
        return true;
    });

    /// <summary>The new program works: from now on it is the one to start.</summary>
    internal void Commit()
    {
        UpdateTrial trial = Memory.Trial!;
        Save(Memory with
        {
            Current = trial.To,
            Previous = trial.From,
            Prepared = null,
            MinimumVersion = UpdateVersions.TryParse(trial.MinimumVersion) is { } minimum && minimum > Minimum
                ? trial.MinimumVersion
                : Minimum.ToString(),
            Trial = null,
            Outcome = new UpdateOutcome(trial.RolloutId, UpdateStates.Succeeded, null)
        });
    }

    /// <summary>The new program does not work: forget it, so that it is not started again.</summary>
    internal void RollBack(string errorCode)
    {
        UpdateTrial trial = Memory.Trial!;
        Save(Memory with
        {
            Current = Memory.Current == trial.To ? null : Memory.Current,
            Previous = Memory.Previous == trial.To ? null : Memory.Previous,
            Prepared = null,
            Trial = null,
            Outcome = new UpdateOutcome(trial.RolloutId, UpdateStates.RolledBack, errorCode)
        });
    }

    internal void Remember(UpdateOutcome outcome) => Save(Memory with { Outcome = outcome });

    public void Dispose()
    {
        _lock?.Dispose();
        _lock = null;
    }

    /// <summary>Tells trouble with the disk apart from trouble with the network.</summary>
    internal static T Guard<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Reject(ex);
        }
    }

    internal static UpdateRejectedException Reject(Exception error) => new(
        error.HResult is DiskFull or HandleDiskFull ? UpdateErrors.DiskFull : UpdateErrors.CannotWrite);

    private string DownloadFile(UpdateManifest manifest) =>
        Path.Combine(_downloads, manifest.PackageSha256 + ".part");

    // From the number, never from a path that was read somewhere.
    private string? ProgramOf(InstalledVersion? version)
    {
        if (UpdateVersions.TryParse(version?.Version) is not { } number)
        {
            return null;
        }

        string program = Path.Combine(_versions, number.ToString(), ProgramFile);
        return File.Exists(program) ? program : null;
    }

    private UpdateMemory Read()
    {
        try
        {
            return JsonSerializer.Deserialize<UpdateMemory>(File.ReadAllBytes(_memoryFile), JsonOptions) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // None yet, or damaged: the program installed by hand is always there.
            return new UpdateMemory();
        }
    }

    // Straight to the disk: this is read after a power cut. A full disk must not make the
    // running program forget how the update ended, so that comes first.
    private void Save(UpdateMemory memory)
    {
        Memory = memory;
        string temporary = _memoryFile + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create))
        {
            file.Write(JsonSerializer.SerializeToUtf8Bytes(memory, JsonOptions));
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, _memoryFile, overwrite: true);
    }

    // Virus scanners like to look at a program that has just been written.
    private static void Rename(string from, string to)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(300 * attempt);
            }
        }
    }

    private static void Extract(
        Stream package,
        string directory,
        long installedBytes,
        CancellationToken cancellationToken)
    {
        string inside = directory + Path.DirectorySeparatorChar;
        long left = installedBytes;
        byte[] buffer = new byte[1 << 16];
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > MaxEntries)
        {
            throw new InvalidDataException();
        }

        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            string path = Path.GetFullPath(Path.Combine(directory, entry.FullName));
            if (!path.StartsWith(inside, StringComparison.OrdinalIgnoreCase) ||
                entry.FullName.Contains(':') ||
                entry.Name.Length == 0)
            {
                throw new InvalidDataException();
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using Stream source = entry.Open();
            using var file = new FileStream(path, FileMode.CreateNew);
            int count;
            while ((count = source.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                left -= count;
                if (left < 0)
                {
                    // More than was signed for.
                    throw new InvalidDataException();
                }

                file.Write(buffer, 0, count);
            }
        }
    }

    private void DeleteOldVersions()
    {
        if (!Directory.Exists(_versions))
        {
            return;
        }

        string?[] kept =
        [
            Memory.Current?.Version, Memory.Previous?.Version, Memory.Prepared?.Version,
            IsInstalledHere ? Path.GetFileName(Path.TrimEndingDirectorySeparator(_programDirectory)) : null
        ];
        foreach (string directory in Directory.GetDirectories(_versions))
        {
            if (!kept.Contains(Path.GetFileName(directory), StringComparer.OrdinalIgnoreCase))
            {
                TryDeleteDirectory(directory);
            }
        }
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            DeleteDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still in use somewhere; the next start tries again.
        }
    }
}
