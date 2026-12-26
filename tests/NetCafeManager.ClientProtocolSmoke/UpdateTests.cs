using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text.Json;
using NetCafeManager.Client.Networking;
using NetCafeManager.Client.Updates;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;
using NetCafeManager.Shared.Updates;
using NetCafeManager.UpdatePackager;

/// <summary>
/// Signed updates on the machine: packing, download, every check before a program is installed,
/// waiting for a quiet moment and going back. The server is played here.
/// </summary>
internal sealed class UpdateTests(Action<bool, string> check) : IDisposable
{
    private const string StartedModeVariable = "NETCAFE_TEST_STARTED_PROGRAM";
    private readonly string _root = Directory.CreateTempSubdirectory("NetCafeManager-CapNhat-").FullName;
    private ECDsa _key = null!;
    private string _releases = null!;
    private int _machines;

    /// <summary>This test program, started by itself as the "new version".</summary>
    internal static bool PlayStartedProgram(string[] arguments)
    {
        if (Environment.GetEnvironmentVariable(StartedModeVariable) is not { } mode || arguments.Length == 0) return false;
        if (mode == "exits") return true;
        if (mode == "works") StartedProgram.FindSignal(arguments, StartedProgram.WhenOnline)!();
        Thread.Sleep(TimeSpan.FromSeconds(30));
        return true;
    }

    internal async Task RunAsync()
    {
        Packing();
        await InstallAsync();
        await ResumeAsync();
        await RefusedAsync();
        await QuietMomentAsync();
        await GoingBackAsync();
        await UnfinishedAsync();
        await FolderAsync();
        await StartedProgramsAsync();
    }

    public void Dispose()
    {
        _key?.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private void Packing()
    {
        string keys = Path.Combine(_root, "khoa");
        SigningKey.Create(keys);
        byte[] secret = File.ReadAllBytes(Path.Combine(keys, SigningKey.FileName));
        check(Fails<IOException>(() => SigningKey.Create(keys)) && File.ReadAllBytes(Path.Combine(keys, SigningKey.FileName)).SequenceEqual(secret), "a signing key is never overwritten");
        _key = SigningKey.Open(keys);
        check(!System.Text.Encoding.Latin1.GetString(secret).Contains(System.Text.Encoding.Latin1.GetString(_key.ExportECPrivateKey()[7..39]), StringComparison.Ordinal), "the key file does not hold the key in clear");

        _releases = Path.Combine(_root, "goi");
        string program = MakeProgram("1.4.1");
        var (manifest, file) = ClientPackage.Create(_key, program, _releases, notes: "  Bản thử  ");
        using (ECDsa known = UpdateSignature.ReadPublicKey(_releases))
        {
            check(UpdateSignature.Open(ReadSigned(file), known) == manifest && manifest is { Version: "1.4.1", MinimumVersion: "1.4.0", Notes: "Bản thử", ConfirmSeconds: 180 }, "a package is packed and its signature opens with the public key");
        }
        using (ZipArchive zip = ZipFile.OpenRead(Path.ChangeExtension(file, ".zip")))
            check(zip.Entries.Sum(entry => entry.Length) == manifest.InstalledBytes && zip.Entries.Any(entry => entry.FullName == "vi/chu.txt") && zip.GetEntry(UpdateSignature.PublicKeyFileName) is not null, "it holds all files, the public key too, and says how many bytes they are");

        string[] before = Directory.GetFiles(_releases);
        bool Refuses(string directory, ECDsa? key = null, string? minimum = null, string? notes = null, int confirm = 180) =>
            Fails<InvalidOperationException>(() => ClientPackage.Create(key ?? _key, directory, _releases, minimum, notes, confirm));
        string other = MakeProgram("1.4.2");
        check(Refuses(program), "a version is published once");
        using (ECDsa stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256)) check(Refuses(other, stranger), "a folder belongs to one key");
        check(Refuses(other, minimum: "1.4.3") && Refuses(other, minimum: "1.3.0") && Refuses(other, minimum: "x") && Refuses(other, notes: new string('a', 201)) && Refuses(other, confirm: 5), "impossible settings are refused");
        check(Refuses(MakeProgram("1.3.0")) && Refuses(_root), "a program without updates and a folder without program are refused");
        File.WriteAllText(Path.Combine(other, "desktop-settings.json"), "{}");
        check(Refuses(other), "the settings of a machine are never packed");
        File.Delete(Path.Combine(other, "desktop-settings.json"));
        check(Directory.GetFiles(_releases).SequenceEqual(before), "a refusal leaves nothing behind");
        ClientPackage.Create(_key, other, _releases);
        ClientPackage.Create(_key, MakeProgram("1.4.0"), _releases);
        ClientPackage.Create(_key, MakeProgram("1.5.0"), _releases, minimumVersion: "1.4.2");
    }

    private async Task InstallAsync()
    {
        Machine machine = NewMachine();
        FakeServer server = Offer("1.4.1");
        using UpdateFolder folder = machine.Open("1.4.0");
        check(folder.FindProgramToStart() is null, "a new machine starts the program installed by hand");
        PreparedUpdate update = (await CheckAsync(server, folder)).Update!;
        check(update.Manifest.Version == "1.4.1" && File.Exists(update.Program) && File.Exists(Path.Combine(Path.GetDirectoryName(update.Program)!, "vi", "chu.txt")), "a good package is downloaded, checked and unpacked");
        string[] states = [.. server.Reports.Select(report => report.State!)];
        check(states[0] == UpdateStates.Downloading && states[^2..].SequenceEqual([UpdateStates.Ready, UpdateStates.Installing]) && server.Reports.All(report => report.ErrorCode is null), "the server hears of each step: " + string.Join(", ", states.Distinct()));
        check(folder.FindProgramToStart() is null && !Directory.Exists(Path.Combine(machine.Updates, "download")), "nothing is switched yet, the download is gone");

        folder.BeginTrial(update.Offer, update.Manifest);
        folder.Commit();
        check(folder.FindProgramToStart() == update.Program, "after the trial the program installed by hand starts the new one");
        folder.Dispose();
        using UpdateFolder next = machine.Open("1.4.1", update.Program);
        check(next.FindProgramToStart() is null && next.IsInstalledHere, "the new program starts nothing else");
        await CheckAsync(server, next);
        check(server.Last == (UpdateStates.Succeeded, null), "it tells the server that it worked");
        server.Offer = Offer("1.4.1", rollout: 2).Offer;
        await CheckAsync(server, next);
        check(server.Last == (UpdateStates.Succeeded, null) && server.Reports[^1].RolloutId == 2, "a machine that already has the version is done at once");
        server.Offer = null;
        check((await CheckAsync(server, next)) is (null, { TotalSeconds: 30 }), "no update: ask again in half a minute");
    }

    private async Task ResumeAsync()
    {
        Machine machine = NewMachine();
        FakeServer server = Offer("1.4.1");
        server.PieceBytes = 700;
        server.BreakAfterPieces = 3;
        using (UpdateFolder folder = machine.Open("1.4.0"))
        {
            check(await FailsAsync<IOException>(() => CheckAsync(server, folder)) && server.Offsets.SequenceEqual([0L, 700, 1400, 2100]), "the connection breaks in the middle");
        }
        server.BreakAfterPieces = int.MaxValue;
        server.Offsets.Clear();
        server.BusyAnswers = 1;
        using UpdateFolder again = machine.Open("1.4.0");
        check((await CheckAsync(server, again)).Update is not null && server.Offsets[0] == 2100 && server.Offsets[1] == 2100, "the next start goes on where it stopped, and waits for its turn");

        // Pieces of another package under the same name are found by the hash.
        Machine second = NewMachine();
        using UpdateFolder other = second.Open("1.4.0");
        Directory.CreateDirectory(Path.Combine(second.Updates, "download"));
        UpdateManifest manifest = Open(server.Offer!);
        File.WriteAllBytes(Path.Combine(second.Updates, "download", manifest.PackageSha256 + ".part"), new byte[500]);
        await CheckAsync(server, other);
        check(server.Last == (UpdateStates.Failed, UpdateErrors.BadHash), "a damaged piece is found");
    }

    private async Task RefusedAsync()
    {
        async Task RefusedWith(string code, string what, FakeServer server, bool downloads, string running = "1.4.0", string? keys = null)
        {
            Machine machine = NewMachine();
            using UpdateFolder folder = machine.Open(running);
            bool idle = (await CheckAsync(server, folder, keys: keys)).Update is null;
            string versions = Path.Combine(machine.Updates, "versions");
            check(idle && server.Last == (UpdateStates.Failed, code) && server.Offsets.Count > 0 == downloads && (!Directory.Exists(versions) || Directory.GetFileSystemEntries(versions).Length == 0) && !Directory.Exists(Path.Combine(machine.Updates, "download")), $"refused: {what}");
            int pieces = server.Offsets.Count;
            await CheckAsync(server, folder, keys: keys);
            check(server.Offsets.Count == pieces && server.Last == (UpdateStates.Failed, code), "  and not tried again: " + what);
        }

        FakeServer changed = Offer("1.4.1");
        changed.Package[^30] ^= 1;
        await RefusedWith(UpdateErrors.BadHash, "one byte of the package was changed on the way", changed, downloads: true);

        using ECDsa stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        FakeServer forged = Offer("1.4.1");
        forged.Offer = forged.Offer! with { Package = UpdateSignature.Sign(Open(forged.Offer), stranger) };
        await RefusedWith(UpdateErrors.BadSignature, "signed by somebody else", forged, downloads: false);

        FakeServer edited = Offer("1.4.1");
        string text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(edited.Offer!.Package.Manifest)).Replace("1.4.1", "1.4.9", StringComparison.Ordinal);
        edited.Offer = edited.Offer with { Package = edited.Offer.Package with { Manifest = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)) } };
        await RefusedWith(UpdateErrors.BadSignature, "the manifest was edited", edited, downloads: false);

        string noKey = Path.Combine(_root, "khong-khoa");
        Directory.CreateDirectory(noKey);
        await RefusedWith(UpdateErrors.NoPublicKey, "the machine has no public key", Offer("1.4.1"), downloads: false, keys: noKey);

        await RefusedWith(UpdateErrors.BadPackage, "the program inside has another version", Handmade("1.4.7", MakeProgram("1.4.2")), downloads: true);
        await RefusedWith(UpdateErrors.BadPackage, "a file wants to go outside the folder", Handmade("1.4.1", MakeProgram("1.4.1"), zip => zip.CreateEntry("../../thoat.txt")), downloads: true);
        await RefusedWith(UpdateErrors.BadPackage, "a hidden stream of a file", Handmade("1.4.1", MakeProgram("1.4.1"), zip => zip.CreateEntry("a.txt:b")), downloads: true);
        await RefusedWith(UpdateErrors.BadPackage, "more bytes than were signed", Handmade("1.4.1", MakeProgram("1.4.1"), installedBytes: 1000), downloads: true);
        await RefusedWith(UpdateErrors.BadPackage, "no zip file at all", Handmade("1.4.1", null), downloads: true);

        // 1.5.0 says that nothing before 1.4.2 is safe any more.
        Machine machine = NewMachine();
        string program;
        using (UpdateFolder folder = machine.Open("1.4.0")) program = await InstallNowAsync(folder, "1.5.0");
        using UpdateFolder now = machine.Open("1.5.0", program);
        FakeServer old = Offer("1.4.1", rollout: 2);
        await CheckAsync(old, now);
        check(old.Last == (UpdateStates.Failed, UpdateErrors.BelowMinimum) && old.Offsets.Count == 0, "refused: older than the minimum of an installed version");
        check((await CheckAsync(Offer("1.4.2", rollout: 3), now)).Update is not null, "going back to the minimum itself is allowed");
    }

    private async Task QuietMomentAsync()
    {
        using UpdateFolder folder = NewMachine().Open("1.4.0");
        FakeServer server = Offer("1.4.1");
        server.Offer = server.Offer! with { WaitSeconds = 7200 };
        var agent = Agent(server, folder, () => true);
        var (update, pause) = await agent.CheckAsync(default);
        check(update is null && pause.TotalSeconds == 30 && server.Last == (UpdateStates.Ready, null), "before the time it is only made ready");
        int pieces = server.Offsets.Count;
        server.Offer = server.Offer with { WaitSeconds = 4 };
        check((await agent.CheckAsync(default)).Pause.TotalSeconds == 4, "it comes back in time");
        server.Offer = server.Offer with { WaitSeconds = 0 };

        bool idle = false;
        agent = Agent(server, folder, () => idle);
        check((await agent.CheckAsync(default)).Update is null && server.Last == (UpdateStates.Ready, null), "a customer is there: wait");
        int looks = 0;
        agent = Agent(server, folder, () => ++looks == 1);
        check((await agent.CheckAsync(default)).Update is null && looks == 2 && server.Last == (UpdateStates.Ready, null), "somebody sits down in the last seconds: wait");
        looks = 0;
        agent = Agent(server, folder, () => ++looks <= 2);
        check((await agent.CheckAsync(default)).Update is null && looks == 3, "even while the server is being told");
        idle = true;
        agent = Agent(server, folder, () => idle);
        server.Closed = true;
        check((await agent.CheckAsync(default)).Update is null, "cancelled in the meantime: nothing happens");
        server.Closed = false;
        check((await agent.CheckAsync(default)).Update is not null && server.Offsets.Count == pieces, "then it goes, without another download");

        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        idle = false;
        check(await FailsAsync<OperationCanceledException>(() => agent.WaitForUpdateAsync(stop.Token)), "waiting ends with the connection");
    }

    private async Task GoingBackAsync()
    {
        Machine machine = NewMachine();
        string first, second;
        using (UpdateFolder folder = machine.Open("1.4.0")) first = await InstallNowAsync(folder, "1.4.1");
        FakeServer server = Offer("1.4.2", rollout: 2);
        using (UpdateFolder folder = machine.Open("1.4.1", first))
        {
            PreparedUpdate update = (await CheckAsync(server, folder)).Update!;
            second = update.Program;
            folder.BeginTrial(update.Offer, update.Manifest);
            folder.RollBack(UpdateErrors.NoHeartbeat);
            int pieces = server.Offsets.Count;
            check((await CheckAsync(server, folder)).Update is null && server.Last == (UpdateStates.RolledBack, UpdateErrors.NoHeartbeat) && server.Offsets.Count == pieces, "a version that did not work is reported and not tried again by itself");
            check(machine.Open("1.4.0").FindProgramToStart() == first, "the next start is the version before");
        }
        using (UpdateFolder folder = machine.Open("1.4.1", first))
        {
            check(!File.Exists(second) && File.Exists(first), "its files are removed, those of the running version stay");
            second = await InstallNowAsync(folder, "1.4.2", rollout: 3);
        }
        using (UpdateFolder folder = machine.Open("1.4.2", second))
        {
            FakeServer back = Offer("1.4.1", rollout: 4);
            PreparedUpdate update = (await CheckAsync(back, folder)).Update!;
            check(update.Program == first && back.Offsets.Count == 0, "the version before is kept and needs no download");
            folder.BeginTrial(update.Offer, update.Manifest);
            folder.Commit();
        }
        using (UpdateFolder folder = machine.Open("1.4.1", first))
        {
            FakeServer back = Offer("1.4.0", rollout: 5);
            PreparedUpdate update = (await CheckAsync(back, folder)).Update!;
            folder.BeginTrial(update.Offer, update.Manifest);
            folder.Commit();
        }
        using UpdateFolder hand = machine.Open("1.4.0");
        check(hand.FindProgramToStart() is null, "back at the version installed by hand, that one is started");
    }

    private async Task UnfinishedAsync()
    {
        Machine machine = NewMachine();
        FakeServer server = Offer("1.4.1");
        PreparedUpdate update;
        using (UpdateFolder folder = machine.Open("1.4.0"))
        {
            update = (await CheckAsync(server, folder)).Update!;
            folder.BeginTrial(update.Offer, update.Manifest);
        }
        using (UpdateFolder folder = machine.Open("1.4.0"))
        {
            await CheckAsync(server, folder);
            check(server.Last == (UpdateStates.RolledBack, UpdateErrors.Interrupted) && folder.FindProgramToStart() is null, "switched off during the trial: the old version stays");
            server.Offer = server.Offer! with { RolloutId = 2 };
            update = (await CheckAsync(server, folder)).Update!;
            folder.BeginTrial(update.Offer, update.Manifest);
        }
        // Only the old program was closed; the new one got through to the server.
        using (UpdateFolder folder = machine.Open("1.4.1", update.Program))
        {
            await CheckAsync(server, folder);
            check(server.Last == (UpdateStates.Succeeded, null), "the new version proves itself without the old one");
        }
        check(machine.Open("1.4.0", open: false).FindProgramToStart() == update.Program, "and is the one to start");
    }

    private async Task FolderAsync()
    {
        Machine machine = NewMachine();
        string program;
        using (UpdateFolder folder = machine.Open("1.4.0"))
        {
            using UpdateFolder second = machine.Open("1.4.0", open: false);
            FakeServer asked = Offer("1.4.1");
            check(!second.TryOpen() && (await CheckAsync(asked, second)) is (null, { TotalSeconds: 2 }) && asked.Reports.Count == 0, "a second window of the machine stays out of it");
            program = await InstallNowAsync(folder, "1.4.1");
        }
        string state = Path.Combine(machine.Updates, "state.json");
        string good = File.ReadAllText(state);
        foreach (string bad in new[] { "", "{", "null", "[1]", good.Replace("\"1.4.1\"", "\"..\\\\..\\\\1.4.1\"", StringComparison.Ordinal) })
        {
            File.WriteAllText(state, bad);
            check(machine.Open("1.4.0", open: false).FindProgramToStart() is null, "a damaged memory leads to the program installed by hand");
        }
        File.WriteAllText(state, good);
        File.Move(program, program + ".x");
        check(machine.Open("1.4.0", open: false).FindProgramToStart() is null, "so does a missing program");
        File.Move(program + ".x", program);
        check(machine.Open("1.4.2", open: false).FindProgramToStart() is null, "a newer one copied there by hand is not overruled");
        using (UpdateFolder folder = machine.Open("1.4.2")) check(folder.Memory is { BaseVersion: "1.4.2", Current: null } && !File.Exists(program), "and what was installed before is cleaned up");

        Machine blocked = NewMachine();
        Directory.CreateDirectory(Path.GetDirectoryName(blocked.Updates)!);
        File.WriteAllText(blocked.Updates, "not a folder");
        FakeServer server = Offer("1.4.1");
        using UpdateFolder none = blocked.Open("1.4.0", open: false);
        await CheckAsync(server, none);
        check(server.Last == (UpdateStates.Failed, UpdateErrors.CannotWrite), "a folder that cannot be written is reported");
    }

    private async Task StartedProgramsAsync()
    {
        string self = Environment.ProcessPath!;
        async Task<(string? Error, bool Stopped)> Start(string mode, double seconds)
        {
            Environment.SetEnvironmentVariable(StartedModeVariable, mode);
            using StartedProgram started = StartedProgram.TryStart(self, StartedProgram.WhenOnline)!;
            string? error = await started.WaitAsync(TimeSpan.FromSeconds(seconds));
            started.Stop();
            Environment.SetEnvironmentVariable(StartedModeVariable, null);
            return (error, await started.WaitAsync(TimeSpan.Zero) is null or UpdateErrors.NotStarted);
        }
        check(await Start("works", 20) == (null, true), "a program that works gives the signal");
        check(await Start("exits", 20) == (UpdateErrors.NotStarted, true), "one that ends at once is noticed");
        check(await Start("silent", 2) == (UpdateErrors.NoHeartbeat, true), "one that says nothing is stopped at the deadline");
        string broken = Path.Combine(_root, "hong.exe");
        File.WriteAllText(broken, "khong phai chuong trinh");
        check(StartedProgram.TryStart(broken, StartedProgram.WhenOnline) is null && StartedProgram.TryStart(broken + "x", StartedProgram.WhenOnline) is null, "a damaged or missing program cannot be started");
        check(StartedProgram.FindSignal([], StartedProgram.WhenOnline) is null && StartedProgram.FindSignal([StartedProgram.WhenOnline, "Global\\Khac"], StartedProgram.WhenOnline) is null && StartedProgram.FindSignal([StartedProgram.WhenOnline, @"Local\NetCafeManager-Started-khong-co"], StartedProgram.WhenOnline) is null, "other arguments are no signal");
    }

    // ------------------------------------------------------------------ helpers
    private sealed record Machine(string Settings, string ByHand)
    {
        internal string Updates => Path.Combine(Settings, "updates");

        internal UpdateFolder Open(string running, string? program = null, bool open = true)
        {
            var folder = new UpdateFolder(Settings, program is null ? ByHand : Path.GetDirectoryName(program)!, new Version(running));
            if (open) folder.TryOpen();
            return folder;
        }
    }

    private Machine NewMachine()
    {
        string directory = Path.Combine(_root, "may-" + ++_machines);
        return new Machine(Path.Combine(directory, "cau-hinh"), Path.Combine(directory, "cai-tay"));
    }

    private UpdateAgent Agent(FakeServer server, UpdateFolder folder, Func<bool> idle, string? keys = null) =>
        new(server, folder, keys ?? _releases, idle) { QuietTime = TimeSpan.FromMilliseconds(5) };

    private Task<(PreparedUpdate? Update, TimeSpan Pause)> CheckAsync(FakeServer server, UpdateFolder folder, string? keys = null) =>
        Agent(server, folder, () => true, keys).CheckAsync(default);

    private async Task<string> InstallNowAsync(UpdateFolder folder, string version, long rollout = 1)
    {
        PreparedUpdate update = (await CheckAsync(Offer(version, rollout), folder)).Update!;
        folder.BeginTrial(update.Offer, update.Manifest);
        folder.Commit();
        return update.Program;
    }

    private FakeServer Offer(string version, long rollout = 1)
    {
        string name = Path.Combine(_releases, "NetCafeManager.Client-" + version);
        return new FakeServer(File.ReadAllBytes(name + ".zip")) { Offer = new UpdateOffer(rollout, ReadSigned(name + ".json"), 0) };
    }

    /// <summary>Signed with the right key, but nothing the packing tool would make.</summary>
    private FakeServer Handmade(string version, string? program, Action<ZipArchive>? change = null, long installedBytes = 10_000_000)
    {
        byte[] package = new byte[3000];
        if (program is not null)
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (string file in Directory.GetFiles(program)) zip.CreateEntryFromFile(file, Path.GetFileName(file));
                zip.CreateEntry(UpdateSignature.PublicKeyFileName);
                change?.Invoke(zip);
            }
            package = memory.ToArray();
        }
        var manifest = new UpdateManifest(UpdateManifest.ClientProduct, version, "1.4.0", package.Length,
            Convert.ToHexString(SHA256.HashData(package)), installedBytes, 180, DateTimeOffset.UtcNow, null);
        return new FakeServer(package) { Offer = new UpdateOffer(1, UpdateSignature.Sign(manifest, _key), 0) };
    }

    private UpdateManifest Open(UpdateOffer offer)
    {
        using ECDsa key = UpdateSignature.ReadPublicKey(_releases);
        return UpdateSignature.Open(offer.Package, key);
    }

    private static SignedManifest ReadSigned(string file) =>
        JsonSerializer.Deserialize<SignedManifest>(File.ReadAllText(file), JsonSerializerOptions.Web)!;

    /// <summary>A folder as "dotnet publish" leaves it, with a library that only has a version.</summary>
    private string MakeProgram(string version)
    {
        string directory = Path.Combine(_root, "ban-dung-" + version);
        if (Directory.Exists(directory)) return directory;
        Directory.CreateDirectory(Path.Combine(directory, "vi"));
        var library = new PersistedAssemblyBuilder(new AssemblyName("NetCafeManager.Client") { Version = new Version(version + ".0") }, typeof(object).Assembly);
        library.DefineDynamicModule("NetCafeManager.Client");
        library.Save(Path.Combine(directory, "NetCafeManager.Client.dll"));
        File.WriteAllBytes(Path.Combine(directory, UpdateFolder.ProgramFile), RandomNumberGenerator.GetBytes(4000));
        File.WriteAllText(Path.Combine(directory, "vi", "chu.txt"), "Tiếng Việt " + version);
        return directory;
    }

    private static bool Fails<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static async Task<bool> FailsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); return false; }
        catch (T) { return true; }
    }

    /// <summary>Answers like the server, with everything passing through JSON as it does there.</summary>
    private sealed class FakeServer(byte[] package) : IServerGateway
    {
        internal UpdateOffer? Offer { get; set; }
        internal byte[] Package => package;
        internal int PieceBytes { get; set; } = 1500;
        internal int BreakAfterPieces { get; set; } = int.MaxValue;
        internal int BusyAnswers { get; set; }
        internal bool Closed { get; set; }
        internal List<long> Offsets { get; } = [];
        internal List<UpdateReport> Reports { get; } = [];
        internal (string? State, string? Error) Last => (Reports[^1].State, Reports[^1].ErrorCode);

        public ConnectionState State => ConnectionState.Connected;

        public Task<TResponse> SendAsync<TRequest, TResponse>(string messageType, TRequest request, CancellationToken cancellationToken)
        {
            object answer = request switch
            {
                UpdateCheckRequest => SessionResult<UpdateCheckResponse>.Success(new UpdateCheckResponse(Offer), ""),
                UpdateDownloadRequest download => Piece(download),
                UpdateReport when Closed => SessionResult<UpdateReport>.Failure("UPDATE_NOT_OPEN", "Đã hủy"),
                UpdateReport report => Keep(report),
                _ => throw new InvalidOperationException(messageType)
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(answer, answer.GetType(), JsonSerializerOptions.Web).Deserialize<TResponse>(JsonSerializerOptions.Web)!);
        }

        private SessionResult<UpdateChunk> Piece(UpdateDownloadRequest request)
        {
            Offsets.Add(request.Offset);
            if (Offsets.Count > BreakAfterPieces) throw new IOException("Mất mạng");
            if (BusyAnswers-- > 0) return SessionResult<UpdateChunk>.Success(new UpdateChunk([], 1), "");
            int start = (int)request.Offset;
            return SessionResult<UpdateChunk>.Success(new UpdateChunk(package[start..Math.Min(package.Length, start + PieceBytes)]), "");
        }

        private SessionResult<UpdateReport> Keep(UpdateReport report)
        {
            Reports.Add(report);
            return SessionResult<UpdateReport>.Success(report, "");
        }

#pragma warning disable CS0067
        public event EventHandler<ConnectionStateChangedEventArgs>? StateChanged;
        public event EventHandler<ServerPushMessageEventArgs>? PushReceived;
        public event Action<IServerGateway, Exception>? HeartbeatFailed;
        public event Action<IServerGateway, SessionBalanceStatus>? BalanceStatusChanged;
        public event Action<IServerGateway, MachineHeartbeatAck>? HeartbeatReceived;
#pragma warning restore CS0067
        public Task ConnectAsync(ServerConnectionOptions options, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ConnectAsync(string serverIp, int port, CancellationToken cancellationToken = default, bool useTls = false, string? expectedCertificateSha256 = null) => throw new NotSupportedException();
        public Task<NetworkMessage> SendRequestAsync(NetworkMessage request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DisconnectAsync() => Task.CompletedTask;
        public void StartHeartbeat(string machineName) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
