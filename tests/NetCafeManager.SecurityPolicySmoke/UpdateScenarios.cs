using System.Security.Cryptography;
using System.Text.Json;
using NetCafeManager.Server.Networking;
using NetCafeManager.Server.Updates;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;
using NetCafeManager.Shared.Updates;

/// <summary>Signed client updates, as the server decides about them. The machines are played here.</summary>
internal sealed class UpdateScenarios(World world, string password, Action<bool, string> check)
{
    internal async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("Updates: packages with a wrong key, changed bytes or a missing file are shown and never sent", Packages);
        await run("Updates: only an administrator who was asked again, to machines that can", Orders);
        await run("Updates: a machine gets exactly its package, piece by piece, and reports to the end", Download);
        await run("Updates: cancelled, replaced and finished ones are closed for the machine", Closing);
        await run("Updates: the time is kept by the clock of the server", Schedule);
        await run("Updates: five machines download at once, a silent one gives its place back", Slots);
    }

    private async Task Packages()
    {
        using var folder = new ReleaseFolder();
        folder.Add("1.4.1", notes: "Bản thử");
        folder.Add("1.4.2", key: ECDsa.Create(ECCurve.NamedCurves.nistP256));
        string changed = folder.Add("1.4.3");
        byte[] bytes = File.ReadAllBytes(changed);
        bytes[^1] ^= 1;
        File.WriteAllBytes(changed, bytes);
        File.Delete(folder.Add("1.4.4"));
        File.WriteAllText(Path.Combine(folder.Path, "hong.json"), "{ khong phai json");
        var store = new ClientReleaseStore(folder.Path);
        IReadOnlyList<UpdatePackageSummary> packages = await store.ListAsync(default);
        string Problem(string file) => packages.Single(package => package.FileName == file).Problem ?? "";
        check(packages.Count == 5 && packages[0] is { Version: "1.4.1", Problem: null, Notes: "Bản thử" }, "The good one comes first.");
        check(Problem("client-1.4.2.json") == UpdateErrors.Describe(UpdateErrors.BadSignature), "Another key: " + Problem("client-1.4.2.json"));
        check(Problem("client-1.4.3.json") == UpdateErrors.Describe(UpdateErrors.BadHash), "Changed bytes: " + Problem("client-1.4.3.json"));
        check(Problem("client-1.4.4.json") == UpdateErrors.Describe(UpdateErrors.PackageMissing), "No file: " + Problem("client-1.4.4.json"));
        check(Problem("hong.json") == UpdateErrors.Describe(UpdateErrors.BadManifest), "No manifest: " + Problem("hong.json"));
        foreach (string version in new[] { "1.4.2", "1.4.3", "1.4.4" }) check(await store.FindAsync(version, null, default) is null, version + " can be sent.");
        check(await store.FindAsync("1.4.1", new string('0', 64), default) is null, "Another package of the same number was taken for it.");

        File.Delete(Path.Combine(folder.Path, UpdateSignature.PublicKeyFileName));
        packages = await store.ListAsync(default);
        check(packages.All(package => package.Problem == UpdateErrors.Describe(UpdateErrors.NoPublicKey)), "Without a key nothing is good.");
        check((await new ClientReleaseStore(null).ListAsync(default)).Count == 0, "No folder, no packages.");
        check((await new ClientReleaseStore(Path.Combine(folder.Path, "khong-co")).ListAsync(default)).Count == 0, "A missing folder is no error.");
    }

    private async Task Orders()
    {
        using var folder = new ReleaseFolder();
        folder.Add("1.4.1");
        await using TestServer server = await TestServer.StartAsync(world, updateDirectory: folder.Path);
        await using RawClient admin = await server.AdministratorAsync(password);
        int client = await AddMachineAsync("MAY-CN-1"), old = await AddMachineAsync("MAY-CN-2"), off = await AddMachineAsync("MAY-CN-3");
        await using RawClient machine = await server.ConnectMachineAsync("MAY-CN-1");
        await using RawClient oldMachine = await server.ConnectMachineAsync("MAY-CN-2", greet: false);

        UpdateOverview overview = await OverviewAsync(admin);
        check(overview.Directory == folder.Path && overview.Packages.Count == 1, "The folder is shown.");
        check(Of(overview, client) is { IsConnected: true, CanUpdate: true, Version: "1.1.0", State: null }, "Connected: " + Of(overview, client));
        check(Of(overview, old) is { IsConnected: true, CanUpdate: false, Version: null }, "Old program: " + Of(overview, old));
        check(Of(overview, off) is { IsConnected: false, CanUpdate: true }, "Never seen: " + Of(overview, off));

        check(await admin.ErrorAsync(NetworkMessageTypes.AdminUpdateStart, new StartUpdateRequest("1.4.1", [client])) == TwoFactorErrorCodes.StepUpPassword, "Sending must ask who it is.");
        check((await admin.StepUpAsync(password)).IsSuccess, "Step-up failed.");
        async Task<string?> Refused(string? version, int[]? machines, DateTimeOffset? time = null) =>
            (await StartAsync(admin, version, machines, time)).ErrorCode;
        check(await Refused("1.4.9", [client]) == UpdateErrors.PackageMissing, "Unknown version.");
        check(await Refused(@"..\1.4.1", [client]) == UpdateErrors.PackageMissing && await Refused(null, [client]) == UpdateErrors.PackageMissing, "Odd version.");
        check(await Refused("1.4.1", []) == "UPDATE_NO_MACHINE" && await Refused("1.4.1", null) == "UPDATE_NO_MACHINE", "No machine.");
        check(await Refused("1.4.1", [client, 999_999]) == "UPDATE_MACHINE_NOT_FOUND", "Unknown machine.");
        check(await Refused("1.4.1", [client, old]) == "UPDATE_CLIENT_TOO_OLD", "A program without updates.");
        check(await Refused("1.4.1", [client], DateTimeOffset.UtcNow.AddDays(31)) == "UPDATE_TOO_LATE", "Too far away.");
        check(await admin.ErrorAsync(NetworkMessageTypes.AdminUpdateStart, new[] { 1 }) == "UPDATE_INVALID_REQUEST", "Not an object.");
        check(Of(await OverviewAsync(admin), client).State is null, "A refused order left something behind.");

        AdminResult<IReadOnlyList<string>> sent = await StartAsync(admin, "1.4.1", [client, off, client]);
        check(sent.IsSuccess && sent.Value!.SequenceEqual(["MAY-CN-1", "MAY-CN-3"]), "Order: " + sent.Message);
        check(Of(await OverviewAsync(admin), off) is { State: UpdateStates.Waiting, TargetVersion: "1.4.1", RequestedBy: "quantri" }, "A machine that is off waits.");
        List<AdministrativeAuditSummary> log = await admin.SendAsync<List<AdministrativeAuditSummary>>(NetworkMessageTypes.AdminAuditList, new { });
        AdministrativeAuditSummary[] orders = [.. log.Where(row => row.Action == NetworkMessageTypes.AdminUpdateStart)];
        check(orders[0] is { Succeeded: true, TargetId: "1.4.1", SourceMachine: "QUAY-CU" } && orders[0].Description.Contains("MAY-CN-1, MAY-CN-3", StringComparison.Ordinal), "Audit: " + orders[0].Description);
        check(orders.Skip(1).Count(row => !row.Succeeded) >= 6, "Refused orders belong into the audit too.");

        // The version of a machine is remembered after it is switched off.
        await oldMachine.DisposeAsync();
        await machine.DisposeAsync();
        for (int i = 0; i < 50 && Of(await OverviewAsync(admin), client).IsConnected; i++) await Task.Delay(100);
        check(Of(await OverviewAsync(admin), client) is { IsConnected: false, Version: "1.1.0", CanUpdate: false }, "Off: " + Of(await OverviewAsync(admin), client));
        await using RawClient newer = await server.ConnectAsync();
        await newer.GreetAsync("1.4.0");
        await newer.HandshakeAsync("MAY-CN-1", world.KeyOf("MAY-CN-1"));
        await newer.DisposeAsync();
        check(Of(await OverviewAsync(admin), client) is { Version: "1.4.0", CanUpdate: true }, "The new version is remembered.");
        await admin.SendAsync<AdminResult<int>>(NetworkMessageTypes.AdminUpdateCancel, new CancelUpdateRequest([client, off]));
    }

    private async Task Download()
    {
        using var folder = new ReleaseFolder();
        string package = folder.Add("1.4.1", bytes: 2 * UpdateChunk.MaxBytes + 1234);
        await using TestServer server = await TestServer.StartAsync(world, updateDirectory: folder.Path);
        await using RawClient admin = await server.AdministratorAsync(password);
        int id = await AddMachineAsync("MAY-CN-4");
        await AddMachineAsync("MAY-CN-5");
        await using RawClient machine = await server.ConnectMachineAsync("MAY-CN-4");
        await using RawClient other = await server.ConnectMachineAsync("MAY-CN-5");
        check(await CheckAsync(machine) is null, "Nothing was ordered yet.");
        check((await admin.StepUpAsync(password)).IsSuccess && (await StartAsync(admin, "1.4.1", [id])).IsSuccess, "Order failed.");

        UpdateOffer offer = (await CheckAsync(machine))!;
        using (ECDsa key = UpdateSignature.ReadPublicKey(folder.Path))
            check(offer.WaitSeconds == 0 && UpdateSignature.Open(offer.Package, key).Version == "1.4.1", "The offer carries the signed manifest.");
        check(await CheckAsync(other) is null, "Another machine got the offer too.");
        check((await PieceAsync(other, offer.RolloutId, 0)).ErrorCode == ClientUpdateService.NotOpenCode, "Another machine may download.");
        check((await PieceAsync(machine, offer.RolloutId + 1, 0)).ErrorCode == ClientUpdateService.NotOpenCode, "Another rollout may be downloaded.");
        foreach (long offset in new[] { -1, new FileInfo(package).Length, long.MaxValue })
            check((await PieceAsync(machine, offer.RolloutId, offset)).ErrorCode == "UPDATE_INVALID_REQUEST", "Offset " + offset);

        using var received = new MemoryStream();
        while (received.Length < new FileInfo(package).Length)
        {
            UpdateChunk piece = (await PieceAsync(machine, offer.RolloutId, received.Length)).Value!;
            check(piece.Data.Length is > 0 and <= UpdateChunk.MaxBytes, "Piece of " + piece.Data.Length);
            received.Write(piece.Data);
            await ReportAsync(machine, offer.RolloutId, UpdateStates.Downloading, (int)(received.Length * 100 / new FileInfo(package).Length));
        }
        check(received.ToArray().SequenceEqual(File.ReadAllBytes(package)), "The pieces do not make the package.");
        check((await machine.HeartbeatAsync()).ComputerId == id, "The connection must live on.");

        foreach (var (state, percent, code) in new (string?, int, string?)[] { ("Khac", 0, null), (null, 0, null), (UpdateStates.Waiting, 0, null), (UpdateStates.Cancelled, 0, null), (UpdateStates.Ready, 101, null), (UpdateStates.Ready, -1, null), (UpdateStates.Failed, 0, "mat khau: abc"), (UpdateStates.Failed, 0, new string('A', 65)) })
            check((await ReportAsync(machine, offer.RolloutId, state, percent, code)).ErrorCode == "UPDATE_INVALID_REQUEST", $"Report {state} {percent} {code}");
        check((await ReportAsync(other, offer.RolloutId, UpdateStates.Failed)).ErrorCode == ClientUpdateService.NotOpenCode, "A machine reported for another.");
        foreach (string state in new[] { UpdateStates.Ready, UpdateStates.Installing })
        {
            check((await ReportAsync(machine, offer.RolloutId, state, 100)).IsSuccess, state);
            check(Of(await OverviewAsync(admin), id).State == state, "The administrator does not see " + state);
        }
        check((await ReportAsync(machine, offer.RolloutId, UpdateStates.RolledBack, 0, UpdateErrors.NoHeartbeat)).IsSuccess, "Going back.");
        check(Of(await OverviewAsync(admin), id) is { State: UpdateStates.RolledBack, ErrorCode: UpdateErrors.NoHeartbeat }, "The reason is missing.");
        check(await CheckAsync(machine) is null, "A failed update is not offered again by itself.");
    }

    private async Task Closing()
    {
        using var folder = new ReleaseFolder();
        folder.Add("1.4.1");
        string later = folder.Add("1.4.2");
        await using TestServer server = await TestServer.StartAsync(world, updateDirectory: folder.Path);
        await using RawClient admin = await server.AdministratorAsync(password);
        int id = await AddMachineAsync("MAY-CN-6");
        await using RawClient machine = await server.ConnectMachineAsync("MAY-CN-6");
        check((await admin.StepUpAsync(password)).IsSuccess, "Step-up failed.");
        async Task<UpdateOffer> Order(string version)
        {
            AdminResult<IReadOnlyList<string>> sent = await StartAsync(admin, version, [id]);
            check(sent.IsSuccess, sent.Message);
            return (await CheckAsync(machine))!;
        }
        Task<AdminResult<int>> Cancel() => admin.SendAsync<AdminResult<int>>(NetworkMessageTypes.AdminUpdateCancel, new CancelUpdateRequest([id]));

        check((await Cancel()).ErrorCode == ClientUpdateService.NotOpenCode, "There was nothing to cancel.");
        UpdateOffer first = await Order("1.4.1");
        check(await Cancel() is { IsSuccess: true, Value: 1, Message: "Đã hủy cập nhật của 1 máy: MAY-CN-6." }, "Cancelling failed.");
        check((await PieceAsync(machine, first.RolloutId, 0)).ErrorCode == ClientUpdateService.NotOpenCode, "A cancelled one can be downloaded.");
        check((await ReportAsync(machine, first.RolloutId, UpdateStates.Installing)).ErrorCode == ClientUpdateService.NotOpenCode, "A cancelled one can be installed.");
        check(await CheckAsync(machine) is null && Of(await OverviewAsync(admin), id).State == UpdateStates.Cancelled, "It is still open.");

        UpdateOffer second = await Order("1.4.1");
        UpdateOffer third = await Order("1.4.2");
        check(third.RolloutId > second.RolloutId && (await ReportAsync(machine, second.RolloutId, UpdateStates.Ready)).ErrorCode == ClientUpdateService.NotOpenCode, "The replaced one is still open.");
        check(Convert.ToInt32(await world.ExecuteAsync("SELECT COUNT(*) FROM dbo.CAP_NHAT_MAY WHERE MaMay = @m AND TrangThai IN (N'ChoNhan', N'DangTai', N'SanSang', N'DangCai')", ("@m", id))) == 1, "A machine has one open update at most.");
        check((await ReportAsync(machine, third.RolloutId, UpdateStates.Installing, 100)).IsSuccess, "Installing.");
        check((await Cancel()).ErrorCode == ClientUpdateService.NotOpenCode, "A running installation cannot be cancelled.");
        check((await ReportAsync(machine, third.RolloutId, UpdateStates.Succeeded)).IsSuccess && (await ReportAsync(machine, third.RolloutId, UpdateStates.Failed)).ErrorCode == ClientUpdateService.NotOpenCode, "The end is final.");

        // Two administrators at once: one of the orders wins, neither fails.
        await using RawClient window = await server.AdministratorAsync(password);
        check((await window.StepUpAsync(password)).IsSuccess, "Second step-up failed.");
        AdminResult<IReadOnlyList<string>>[] both = await Task.WhenAll(StartAsync(admin, "1.4.1", [id]), StartAsync(window, "1.4.1", [id]));
        check(both.All(result => result.IsSuccess), "Two orders at once: " + string.Join(", ", both.Select(result => result.ErrorCode)));

        await Order("1.4.2");
        File.Delete(later);
        check(await CheckAsync(machine) is null, "A package that is gone was offered.");
        check(Of(await OverviewAsync(admin), id) is { State: UpdateStates.Failed, ErrorCode: UpdateErrors.PackageMissing }, "Nobody is told that it is gone.");
    }

    private async Task Schedule()
    {
        using var folder = new ReleaseFolder();
        folder.Add("1.4.1");
        var clock = new ManualClock();
        await using TestServer server = await TestServer.StartAsync(world, clock: clock, updateDirectory: folder.Path);
        await using RawClient admin = await server.AdministratorAsync(password);
        int id = await AddMachineAsync("MAY-CN-7");
        await using RawClient machine = await server.ConnectMachineAsync("MAY-CN-7");
        check((await admin.StepUpAsync(password)).IsSuccess, "Step-up failed.");
        DateTimeOffset time = clock.GetUtcNow().AddHours(3);
        check((await StartAsync(admin, "1.4.1", [id], time)).IsSuccess, "Order failed.");
        check((await CheckAsync(machine))!.WaitSeconds == 3 * 3600, "Three hours to wait.");
        check(Of(await OverviewAsync(admin), id).NotBefore == time, "The time is shown.");
        clock.Advance(TimeSpan.FromHours(3) - TimeSpan.FromSeconds(1.5));
        check((await CheckAsync(machine))!.WaitSeconds == 2, "Not a moment too early.");
        clock.Advance(TimeSpan.FromSeconds(2));
        check((await CheckAsync(machine))!.WaitSeconds == 0, "Now.");
    }

    private Task Slots()
    {
        var clock = new Stopwatch();
        var slots = new DownloadSlots(5, clock);
        for (int machine = 1; machine <= 5; machine++) check(slots.TryUse(machine), "Machine " + machine);
        check(!slots.TryUse(6) && slots.TryUse(3), "The sixth waits, the others go on.");
        slots.Leave(2);
        check(slots.TryUse(6) && !slots.TryUse(7), "One left, one came.");
        clock.Advance(TimeSpan.FromSeconds(10));
        check(slots.TryUse(6) && !slots.TryUse(7), "Ten seconds are no silence.");
        clock.Advance(TimeSpan.FromSeconds(10));
        check(slots.TryUse(7) && slots.TryUse(8), "Machines that were switched off block the rest.");
        return Task.CompletedTask;
    }

    private async Task<int> AddMachineAsync(string name)
    {
        await world.AddMachineAsync(name, MachineDeviceTypes.Client);
        return Convert.ToInt32(await world.ExecuteAsync("SELECT MaMay FROM dbo.MAY_TINH WHERE TenMay = @n", ("@n", name)));
    }

    private static MachineUpdateSummary Of(UpdateOverview overview, int machine) => overview.Machines.Single(row => row.ComputerId == machine);

    private static Task<UpdateOverview> OverviewAsync(RawClient admin) =>
        admin.SendAsync<UpdateOverview>(NetworkMessageTypes.AdminUpdateOverview, new { });

    private static Task<AdminResult<IReadOnlyList<string>>> StartAsync(RawClient admin, string? version, int[]? machines, DateTimeOffset? time = null) =>
        admin.SendAsync<AdminResult<IReadOnlyList<string>>>(NetworkMessageTypes.AdminUpdateStart, new StartUpdateRequest(version, machines, time));

    private static async Task<UpdateOffer?> CheckAsync(RawClient machine) =>
        (await machine.SendAsync<SessionResult<UpdateCheckResponse>>(NetworkMessageTypes.MachineUpdateCheck, new UpdateCheckRequest())).Value!.Offer;

    private static Task<SessionResult<UpdateChunk>> PieceAsync(RawClient machine, long rollout, long offset) =>
        machine.SendAsync<SessionResult<UpdateChunk>>(NetworkMessageTypes.MachineUpdateDownload, new UpdateDownloadRequest(rollout, offset));

    private static Task<SessionResult<UpdateReport>> ReportAsync(RawClient machine, long rollout, string? state, int percent = 0, string? code = null) =>
        machine.SendAsync<SessionResult<UpdateReport>>(NetworkMessageTypes.MachineUpdateReport, new UpdateReport(rollout, state, percent, code));

    /// <summary>For code that measures time instead of reading the date.</summary>
    private sealed class Stopwatch : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan time) => _ticks += time.Ticks;
    }

    /// <summary>What the packing tool writes, with bytes that are no real program.</summary>
    private sealed class ReleaseFolder : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        internal string Path { get; } = Directory.CreateTempSubdirectory("NetCafeManager-CapNhat-").FullName;

        internal ReleaseFolder() => File.WriteAllText(
            System.IO.Path.Combine(Path, UpdateSignature.PublicKeyFileName), _key.ExportSubjectPublicKeyInfoPem());

        /// <summary>Returns the path of the package itself.</summary>
        internal string Add(string version, string? notes = null, ECDsa? key = null, int bytes = 5000)
        {
            byte[] content = RandomNumberGenerator.GetBytes(bytes);
            string name = System.IO.Path.Combine(Path, "client-" + version);
            File.WriteAllBytes(name + ".zip", content);
            var manifest = new UpdateManifest(UpdateManifest.ClientProduct, version, "1.4.0", bytes,
                Convert.ToHexString(SHA256.HashData(content)), bytes, UpdateManifest.DefaultConfirmSeconds, DateTimeOffset.UtcNow, notes);
            File.WriteAllText(name + ".json", JsonSerializer.Serialize(UpdateSignature.Sign(manifest, key ?? _key), RawClient.Web));
            return name + ".zip";
        }

        public void Dispose()
        {
            _key.Dispose();
            Directory.Delete(Path, recursive: true);
        }
    }
}
