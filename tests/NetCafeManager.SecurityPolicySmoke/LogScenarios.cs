using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Networking;
using NetCafeManager.Server.Operations;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Operations;

/// <summary>The log file: what is in it, when it starts anew, and what happens when the disk fails.</summary>
internal sealed class LogScenarios(World world, string adminPassword, string customerPassword, Action<bool, string> check)
{
    internal async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("Log: one JSON object per line, whatever is in it", Lines);
        await run("Log: a new file every day and when one is full, the oldest go", Files);
        await run("Log: a disk that fails stops nobody and loses nothing that fits in memory", BrokenDisk);
        await run("Log: a flood cannot push the old lines out", Flood);
        await run("Log: the story of a customer can be followed over the network", Story);
        await run("Log: what repeats all day is summed up every five minutes", Activity);
        await run("Log: settings", Settings);
    }

    private async Task Lines()
    {
        using var folder = new Folder();
        Exception sql = await SqlErrorAsync();
        await using (var file = new LogFile(new LogOptions { Directory = folder.Path }))
        {
            file.Add(new LogEntry(file.Now, LogLevel.Warning, "THU", "Hết giờ: \"MAY-01\"\r\n{\"event\":\"GIA_MAO\"}", [("money", 12.34), ("count", 5), ("ok", true), ("nothing", null)]));
            file.Add(new LogEntry(file.Now, LogLevel.Error, "LOI", null, [], new InvalidOperationException("mat-khau-trong-loi", sql)));
            file.Add(new LogEntry(file.Now, LogLevel.Info, "HONG", "\ud800", [("x", "\udc00")]));
            file.Add(new LogEntry(file.Now, LogLevel.Info, "DAI", new string('x', 9_999), []));
            file.Add(new LogEntry(file.Now, LogLevel.Error, "MANG", null, [], new IOException(null, new SocketException((int)SocketError.AddressAlreadyInUse))));
        }

        string raw = File.ReadAllText(Directory.GetFiles(folder.Path).Single());
        List<JsonElement> lines = Read(folder.Path);
        check(lines.Count == 5 && raw.EndsWith('\n') && raw.Contains("Hết giờ", StringComparison.Ordinal), "Five lines, readable Vietnamese: " + raw[..Math.Min(raw.Length, 400)]);
        check(Text(lines[0], "level") == "WARNING" && lines[0].GetProperty("money").GetDouble() == 12.3 && lines[0].GetProperty("ok").GetBoolean() && !lines[0].TryGetProperty("nothing", out _), "Fields: " + lines[0]);
        check(DateTimeOffset.UtcNow - lines[0].GetProperty("time").GetDateTimeOffset() < TimeSpan.FromMinutes(1), "Time: " + lines[0]);
        check(Text(lines[1], "exception") == "InvalidOperationException > SqlException" && lines[1].GetProperty("sqlError").GetInt32() == 208, "Error: " + lines[1]);
        check(!raw.Contains("mat-khau-trong-loi", StringComparison.Ordinal) && !raw.Contains("KhongCoBang", StringComparison.Ordinal), "The message of an exception can hold anything.");
        check(Text(lines[2], "event") == "HONG", "Broken text still leaves a line.");
        check(Text(lines[3], "text")!.Length == 4_000, "Long text is cut.");
        check(Text(lines[4], "socketError") == "AddressAlreadyInUse", "Network error: " + lines[4]);
    }

    private async Task Files()
    {
        using var folder = new Folder();
        var clock = new ManualClock();
        string today = Day(clock, 0);
        foreach (int days in new[] { 5, 9, 10, 11, 40 }) File.WriteAllText(In(folder, $"server-{Day(clock, -days)}.jsonl"), "{}\n");
        string[] foreign = ["server-ghi-chu.jsonl", $"server-{Day(clock, -90)}.txt", $"server-{Day(clock, -90)}-cu.jsonl"];
        foreach (string name in foreign) File.WriteAllText(In(folder, name), "x");
        // A computer that was switched off in the middle of a line.
        File.WriteAllText(In(folder, $"server-{today}.jsonl"), "{}\n{\"time\":\"20");

        var options = new LogOptions { Directory = folder.Path, KeepDays = 10, MaximumFileBytes = 1_000 };
        await using (var file = new LogFile(options, clock))
        {
            Add(file, "A", 300);
            await Until(() => Shared(In(folder, $"server-{today}.jsonl")).Contains("\"A\"", StringComparison.Ordinal), "The line must be written.");
            check(Names(folder).Length == 3, "Ten days are kept, older ones must go: " + string.Join(", ", Names(folder)));
            string[] lines = Shared(In(folder, $"server-{today}.jsonl")).Split('\n');
            check(lines.Length == 4 && lines[1] == "{\"time\":\"20" && lines[2].Contains("\"A\"", StringComparison.Ordinal), "A new line must not hang on to the broken one.");
            check(foreign.All(name => File.Exists(In(folder, name))), "Files of others were deleted.");

            // The same folder for a second server by mistake.
            await using (var second = new LogFile(options, clock)) Add(second, "B", 10);
            check(Shared(In(folder, $"server-{today}-2.jsonl")).Contains("\"B\"", StringComparison.Ordinal), "The second server needs a file of its own.");

            for (int i = 0; i < 6; i++) Add(file, "C", 300);
            await Until(() => File.Exists(In(folder, $"server-{today}-3.jsonl")), "A full file must be followed by another.");
            clock.Advance(TimeSpan.FromDays(1));
            Add(file, "D", 10);
            await Until(() => File.Exists(In(folder, $"server-{Day(clock, 0)}.jsonl")), "A new day needs a new file.");
        }

        check(Names(folder).All(name => new FileInfo(In(folder, name)).Length < 1_500), "No file may be much longer than allowed.");
        await using (var small = new LogFile(options with { MaximumTotalBytes = 1_200 }, clock)) Add(small, "E", 10);
        string[] left = Names(folder);
        check(left.Length is 1 or 2 && left.Contains($"server-{Day(clock, 0)}.jsonl"), "Together they may not be longer than allowed: " + string.Join(", ", left));
    }

    private async Task BrokenDisk()
    {
        using var folder = new Folder();
        string blocked = In(folder, "log");
        File.WriteAllText(blocked, "a file where the folder should be");
        var options = new LogOptions { Directory = blocked, RetryAfter = TimeSpan.FromMilliseconds(100), QueueLength = 50 };
        await using (var file = new LogFile(options))
        {
            Add(file, "FIRST", 10);
            await Until(() => file.GetStatus().Problem is not null, "The problem must be known.");
            HealthItem bad = await HealthAsync(file);
            check(bad.Level == HealthLevels.Warning && bad.Message.StartsWith("Không ghi được log", StringComparison.Ordinal), "Health: " + bad);
            for (int i = 0; i < 80; i++) Add(file, "WAITING", 10);

            File.Delete(blocked);
            await Until(() => file.GetStatus().Problem is null && Directory.Exists(blocked), "It must go on by itself.");
            await Until(() => Read(blocked).Any(line => Text(line, "event") == "LOG_LINES_DROPPED"), "What did not fit must be counted.");
            List<JsonElement> lines = Read(blocked);
            int kept = lines.Count(line => Text(line, "event") == "WAITING");
            int dropped = lines.Where(line => Text(line, "event") == "LOG_LINES_DROPPED").Sum(line => line.GetProperty("count").GetInt32());
            check(Text(lines[0], "event") == "FIRST" && kept is >= 50 and < 80 && kept + dropped == 80, $"kept {kept}, dropped {dropped}");
            check((await HealthAsync(file)) is { Level: HealthLevels.Warning } told && told.Message.StartsWith("Đã bỏ bớt", StringComparison.Ordinal), "Dropped lines must be told.");
        }

        // Closing must not wait for a disk that never comes back.
        File.WriteAllText(blocked + "2", "x");
        var never = new LogFile(options with { Directory = blocked + "2" });
        Add(never, "LOST", 10);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await never.DisposeAsync();
        check(watch.Elapsed < TimeSpan.FromSeconds(5), "Closing took " + watch.Elapsed);
        Add(never, "AFTER THE END", 10);
    }

    private async Task Flood()
    {
        using var folder = new Folder();
        var clock = new ManualClock();
        await using (var file = new LogFile(new LogOptions { Directory = folder.Path, MaximumLinesPerMinute = 100 }, clock))
        {
            for (int i = 0; i < 1_000; i++) Add(file, "NOISE", 10);
            file.Add(new LogEntry(file.Now, LogLevel.Error, "IMPORTANT", null, []));
            clock.Advance(TimeSpan.FromMinutes(1));
            Add(file, "LATER", 10);
        }

        List<JsonElement> lines = Read(folder.Path);
        int Count(string name) => lines.Count(line => Text(line, "event") == name);
        check(Count("NOISE") == 100 && Count("IMPORTANT") == 1 && Count("LATER") == 1, $"{Count("NOISE")} {Count("IMPORTANT")} {Count("LATER")}");
        check(lines.Where(line => Text(line, "event") == "LOG_LINES_DROPPED").Sum(line => line.GetProperty("count").GetInt32()) == 900, "All the others must be counted.");
    }

    private async Task Story()
    {
        using var folder = new Folder();
        LogFile? before = ServerLog.File;
        await using var file = new LogFile(new LogOptions { Directory = folder.Path });
        ServerLog.File = file;
        try
        {
            string purchase;
            await using (var server = await TestServer.StartAsync(world))
            {
                await using (RawClient customer = await server.ConnectMachineAsync("MAY-CU"))
                {
                    await customer.LoginAsync("khach-cu", "SaiMatKhau!");
                    check((await customer.LoginAsync("khach-cu", customerPassword)).IsSuccess, "Login.");
                    for (int i = 0; i < 5; i++) await customer.HeartbeatAsync();
                    NetworkMessage message = TestServer.Message(NetworkMessageTypes.ProductPurchase, new { });
                    purchase = message.Id;
                    await customer.ExchangeAsync(message);
                    await customer.ErrorAsync(NetworkMessageTypes.AdminCustomerList, new { });
                    await customer.ExchangeAsync("KHACH_TU_DAT_TEN", new { });
                }

                await using RawClient stranger = await server.ConnectAsync();
                await stranger.SendRawAsync(TestServer.Message("", new { }));
                await stranger.IsClosedWithinAsync(5);
                await using RawClient admin = await server.AdministratorAsync(adminPassword);
                HealthReport report = await admin.SendAsync<HealthReport>(NetworkMessageTypes.AdminHealthGet, new { });
                check(report.Items.Single(item => item.Key == "LOG") is { Level: HealthLevels.Good } good && good.Message.Contains(folder.Path, StringComparison.Ordinal), "Health must show the log.");
            }

            await Until(() => Read(folder.Path).Count(line => Text(line, "event") == "CONNECTION_CLOSED") == 3, "Three connections must be closed in the log.");
            List<JsonElement> all = Read(folder.Path);
            JsonElement[] story = [.. all.Where(line => Text(line, "machine") == "MAY-CU")];
            long connection = story[0].GetProperty("connection").GetInt64();
            check(story.All(line => line.GetProperty("connection").GetInt64() == connection), "One connection, one number.");
            check(all.Where(line => Text(line, "event") == "CONNECTION_OPENED").Select(line => line.GetProperty("connection").GetInt64()).Distinct().Count() == 3, "Every connection has its own.");
            JsonElement[] logins = [.. story.Where(line => Text(line, "type") == NetworkMessageTypes.AuthLogin && Text(line, "event") == "REQUEST")];
            check(logins.Length == 2 && Text(logins[0], "level") == "WARNING" && Text(logins[0], "code") == "AUTH_INVALID_CREDENTIALS" && Text(logins[1], "role") == "Client" && logins[1].GetProperty("success").GetBoolean(),
                "Logins: " + string.Join('\n', logins));
            check(story.Single(line => Text(line, "request") == purchase) is var bought && Text(bought, "code")!.StartsWith("PURCHASE_", StringComparison.Ordinal) && bought.TryGetProperty("elapsedMs", out _), "A request is found by its id.");
            check(story.Count(line => Text(line, "type") == NetworkMessageTypes.MachineHeartbeat) == 0, "Heartbeats that went well must not fill the log.");
            check(story.Any(line => Text(line, "code") == "ADMIN_AUTHORIZATION_REQUIRED"), "What was refused must be there.");
            check(story.Any(line => Text(line, "type") == "UNKNOWN") && all.All(line => !line.ToString().Contains("KHACH_TU_DAT_TEN", StringComparison.Ordinal)), "A name the client made up must not.");
            check(story.Single(line => Text(line, "event") == "CONNECTION_CLOSED").GetProperty("requests").GetInt32() == 13, "Requests: " + story.Last());
            check(all.Any(line => Text(line, "event") == "BAD_MESSAGE"), "A message that is none must be told.");
            check(all.Any(line => Text(line, "event") == "LISTENING"), "The start must be there.");
            string raw = string.Concat(all);
            foreach (string secret in world.Secrets.Concat([adminPassword, customerPassword, "SaiMatKhau!", "khach-cu", "quantri"]))
                check(!raw.Contains(secret, StringComparison.OrdinalIgnoreCase), "A secret or a person is in the log file.");
        }
        finally
        {
            ServerLog.File = before;
        }

        // What a line says about an error depends on what broke.
        using var broken = new Folder();
        await using (var kinds = new LogFile(new LogOptions { Directory = broken.Path }))
        {
            ServerLog.File = kinds;
            try
            {
                foreach (Exception error in new Exception[] { new IOException(), new SocketException(), new OperationCanceledException(), new InvalidDataException(), await SqlErrorAsync() })
                    RequestLog.ConnectionFailed(error);
            }
            finally
            {
                ServerLog.File = before;
            }
        }

        List<JsonElement> told = Read(broken.Path);
        check(string.Join(' ', told.Select(line => Text(line, "event"))) == "CONNECTION_LOST CONNECTION_LOST CONNECTION_LOST BAD_MESSAGE REQUEST_FAILED", string.Join('\n', told));
        check(told[4].GetProperty("sqlError").GetInt32() == 208 && Text(told[4], "stack")!.Contains("SqlCommand", StringComparison.Ordinal), "The place of the fault: " + told[4]);
    }

    private async Task Activity()
    {
        using var folder = new Folder();
        LogFile? before = ServerLog.File;
        await using (var file = new LogFile(new LogOptions { Directory = folder.Path }))
        {
            ServerLog.File = file;
            try
            {
                foreach (int minutes in new[] { 4, 5 })
                {
                    var clock = new ManualClock();
                    var metrics = new ServerMetrics(clock);
                    var job = new DatabaseBackupJob(world.Connection, new BackupOptions(), clock);
                    var connections = new MachineConnectionRegistry(clock);
                    var checks = new HealthChecks(world.Connection, job, metrics, connections, null, new HealthLimits(), clock);
                    var monitor = new HealthMonitor(checks, job, metrics, connections, timeProvider: clock);
                    clock.Advance(TimeSpan.FromMinutes(minutes));
                    metrics.RequestServed(TimeSpan.FromMilliseconds(100));
                    metrics.RequestServed(TimeSpan.FromMilliseconds(300));
                    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await monitor.RunAsync(stop.Token); } catch (OperationCanceledException) { }
                }
            }
            finally
            {
                ServerLog.File = before;
            }
        }

        JsonElement[] told = [.. Read(folder.Path).Where(line => Text(line, "event") == "ACTIVITY")];
        check(told.Length == 1, "Once, and only after five minutes: " + told.Length);
        check(told[0].GetProperty("requests").GetInt32() == 2 && told[0].GetProperty("averageMs").GetDouble() == 200 && told[0].GetProperty("memoryMb").GetInt32() > 0, told[0].ToString());
    }

    private Task Settings()
    {
        const string folder = "NETCAFE_LOG_DIRECTORY", days = "NETCAFE_LOG_KEEP_DAYS";
        // A full path looks different on Windows and on Linux.
        string full = Path.Combine(Path.GetTempPath(), "Log cua Server");
        try
        {
            check(LogOptions.FromEnvironment() is { Directory: null, KeepDays: 30 }, "Off unless a folder is configured.");
            Environment.SetEnvironmentVariable(folder, full);
            Environment.SetEnvironmentVariable(days, "7");
            check(LogOptions.FromEnvironment() is { KeepDays: 7 } both && both.Directory == full, "Both settings.");
            foreach ((string name, string value) in new[] { (folder, "log"), (days, "0"), (days, "-1"), (days, "abc") })
            {
                Environment.SetEnvironmentVariable(folder, null);
                Environment.SetEnvironmentVariable(days, null);
                Environment.SetEnvironmentVariable(name, value);
                try
                {
                    LogOptions.FromEnvironment();
                    check(false, $"{name}={value} must stop the start.");
                }
                catch (InvalidOperationException ex) when (ex.Message.StartsWith(name, StringComparison.Ordinal)) { }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(folder, null);
            Environment.SetEnvironmentVariable(days, null);
        }

        return Task.CompletedTask;
    }

    private async Task<HealthItem> HealthAsync(LogFile file)
    {
        var checks = new HealthChecks(
            world.Connection, new DatabaseBackupJob(world.Connection, new BackupOptions()), new ServerMetrics(),
            new MachineConnectionRegistry(TimeProvider.System), null, new HealthLimits(), TimeProvider.System, file);
        return (await checks.RunAsync(CancellationToken.None)).Single(item => item.Key == "LOG");
    }

    private async Task<Exception> SqlErrorAsync()
    {
        try
        {
            await world.ExecuteAsync("SELECT 1 FROM dbo.KhongCoBang");
            throw new InvalidOperationException("The table exists.");
        }
        catch (SqlException ex)
        {
            return ex;
        }
    }

    private static void Add(LogFile file, string name, int length) =>
        file.Add(new LogEntry(file.Now, LogLevel.Info, name, new string('x', length), []));

    private async Task Until(Func<bool> done, string message)
    {
        for (int i = 0; i < 100 && !done(); i++) await Task.Delay(50);
        check(done(), message);
    }

    private static List<JsonElement> Read(string folder) =>
        [.. Directory.GetFiles(folder, "*.jsonl").Order().SelectMany(path => Shared(path).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            .Select(line => JsonDocument.Parse(line).RootElement)];

    // As any program that shows a growing file has to open it.
    private static string Shared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string? Text(JsonElement line, string name) =>
        line.TryGetProperty(name, out JsonElement value) ? value.GetString() : null;

    private static string Day(TimeProvider clock, int days) => clock.GetLocalNow().AddDays(days).ToString("yyyyMMdd");

    private static string In(Folder folder, string name) => Path.Combine(folder.Path, name);

    private static string[] Names(Folder folder) =>
        [.. Directory.GetFiles(folder.Path).Select(path => Path.GetFileName(path)).Where(name => name.Length is 21 or 23 && name.EndsWith(".jsonl", StringComparison.Ordinal))];

    private sealed class Folder : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("NetCafeManager-Log-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
