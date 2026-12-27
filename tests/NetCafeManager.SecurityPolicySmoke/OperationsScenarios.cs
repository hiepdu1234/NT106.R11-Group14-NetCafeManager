using Microsoft.Data.SqlClient;
using NetCafeManager.Infrastructure.Database;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Networking;
using NetCafeManager.Server.Operations;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Operations;

/// <summary>Automatic backups, health checks and alerts.</summary>
internal sealed class OperationsScenarios(World world, string password, Action<bool, string> check)
{
    // Nothing listens there, so this is what the server sees when SQL Server is switched off.
    private const string NoDatabase = "Server=tcp:127.0.0.1,1;Database=KhongCo;Integrated Security=True;TrustServerCertificate=True";
    private readonly string _database = new SqlConnectionStringBuilder(world.Connection).InitialCatalog;

    internal async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        // The backup is a file written by SQL Server; one in a container writes it elsewhere.
        object? computer = await world.ExecuteAsync("SELECT SERVERPROPERTY('ComputerNamePhysicalNetBIOS')");
        if (string.Equals(computer as string, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            await run("Backup: restored and checked before it counts, then old copies go", BackingUp);
            await run("Backup: damage that no checksum shows is found by the restore test", () => Damaged("UQ_TAI_KHOAN_TenDangNhap"));
            await run("Backup: the same in an index on a computed column", () => Damaged("UX_TAI_KHOAN_TenDangNhapNormalized"));
            await run("Backup: due when the newest is too old, whatever the clock did", Schedule);
            await run("Backup: a failure is reported, keeps the old copies and is tried again", Failure);
            await run("Backup: over the network, for administrators only, one at a time", BackupOverTcp);
        }
        else
        {
            Console.Error.WriteLine("SKIP backups: SQL Server runs on another computer.");
        }

        await run("Health: everything is good, then each thing goes wrong", Levels);
        await run("Health: SQL Server is off and the signed-in administrator is told", WithoutDatabase);
        await run("Alerts: each change once, newest first", Alerts);
        await run("Alerts: mail only for what lasts, once, and when it is over", Mail);
    }

    private async Task BackingUp()
    {
        using var folder = new TemporaryFolder();
        var clock = new ManualClock();
        DatabaseBackupJob job = Job(folder.Path, clock);
        string[] old = [.. Enumerable.Range(20, 5).Select(days => FileName(clock.GetUtcNow().AddDays(-days)))];
        string[] foreign = ["ghi-chu.txt", _database + "_truoc-khi-sua.bak", FileName(clock.GetUtcNow().AddDays(-90), _database + "_KHAC")];
        foreach (string name in old.Concat(foreign)) File.WriteAllText(Path.Combine(folder.Path, name), "x");
        check(job.GetStatus().Files.Select(file => file.Name).SequenceEqual(old), "Only the own files are listed, newest first.");

        // A server switched off half way leaves the temporary database in this state.
        string left = "[" + _database + SqlServerBackupRestoreService.TestDatabaseSuffix + "]";
        string seed = Path.Combine(folder.Path, "do-dang.bak");
        await new SqlServerBackupRestoreService().BackupAsync(world.Connection, seed);
        await world.ExecuteAsync(
            $"DECLARE @d nvarchar(260) = CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(200)), @s nvarchar(max); " +
            $"SELECT @s = STRING_AGG(CAST(N'MOVE ''' + name + N''' TO ''' + @d + N'{_database}_do-dang_' + CAST(file_id AS nvarchar(9)) + N'.tmp''' AS nvarchar(max)), N', ') FROM sys.database_files; " +
            $"SET @s = N'RESTORE DATABASE {left} FROM DISK = ''{seed}'' WITH NORECOVERY, ' + @s; EXEC (@s);");

        check(await job.RunDueAsync(CancellationToken.None), "The newest copy is 20 days old, so it is time.");
        BackupStatus status = job.GetStatus();
        check(status.LastAttempt is { Succeeded: true, RestoreTested: true }, "Backup: " + status.LastAttempt?.Message);
        check(status.Files.Select(file => file.Name).SequenceEqual([FileName(clock.GetUtcNow()), old[0], old[1]]),
            "The new one and two old ones must stay: " + string.Join(", ", status.Files.Select(file => file.Name)));
        check(foreign.All(name => File.Exists(Path.Combine(folder.Path, name))), "Files of others were deleted.");
        check(!Directory.EnumerateFiles(folder.Path, "*dang-tao*").Any(), "The unfinished file must be gone.");
        check(await world.ExecuteAsync("SELECT DB_ID(@n)", ("@n", left.Trim('[', ']'))) is DBNull, "The temporary database must be dropped.");
        check(status.NextAt == status.Files[0].CreatedAt + TimeSpan.FromHours(24), "Next in one day.");

        // The rehearsal of the runbook: the file alone brings everything back under another name.
        var other = new SqlConnectionStringBuilder(world.Connection) { InitialCatalog = _database + "_PhucHoi", Pooling = false };
        try
        {
            await new SqlServerBackupRestoreService().RestoreAsync(other.ConnectionString, Path.Combine(folder.Path, status.Files[0].Name));
            const string count = "SELECT CONCAT((SELECT COUNT(*) FROM dbo.TAI_KHOAN), '|', (SELECT COUNT(*) FROM dbo.MAY_TINH), '|', (SELECT SUM(SoDu) FROM dbo.TAI_KHOAN))";
            object? restored = await new World(other.ConnectionString).ExecuteAsync(count);
            check(Equals(restored, await world.ExecuteAsync(count)), "The restored database differs: " + restored);
        }
        finally
        {
            await TestServer.DropDatabaseAsync(other.ConnectionString);
        }
    }

    private async Task Damaged(string index)
    {
        using var folder = new TemporaryFolder();
        string seed = Path.Combine(folder.Path, "goc.bak");
        var broken = new SqlConnectionStringBuilder(world.Connection) { InitialCatalog = _database + "_Hong", Pooling = false };
        var backups = new SqlServerBackupRestoreService();
        await backups.BackupAsync(world.Connection, seed);
        try
        {
            await backups.RestoreAsync(broken.ConnectionString, seed);
            // One index entry now points to an account that does not exist. Written through the
            // buffer pool, so the page gets a correct checksum and SQL Server saves it gladly.
            await new World(broken.ConnectionString).ExecuteAsync("""
                DECLARE @page int, @database int = DB_ID(), @s nvarchar(400);
                SELECT TOP (1) @page = p.allocated_page_page_id
                FROM sys.indexes i
                CROSS APPLY sys.dm_db_database_page_allocations(DB_ID(), i.object_id, i.index_id, NULL, 'DETAILED') p
                WHERE i.object_id = OBJECT_ID(N'dbo.TAI_KHOAN') AND i.name = @index
                  AND p.page_type = 2 AND p.page_level = 0;
                IF @page IS NULL THROW 51000, 'The index to damage has no page.', 1;
                SET @s = CONCAT(N'DBCC WRITEPAGE(', @database, N', 1, ', @page, N', 97, 4, 0x7F7F7F7F, 0) WITH NO_INFOMSGS');
                EXEC (@s);
                """, ("@index", index));
            DatabaseBackupJob job = new(broken.ConnectionString, new BackupOptions { Directory = folder.Path }, new ManualClock());
            check(await job.RunDueAsync(CancellationToken.None), "It must be tried.");
            BackupStatus status = job.GetStatus();
            check(status.LastAttempt is { Succeeded: false } failed && failed.Message.StartsWith("Bản sao không phục hồi thử được", StringComparison.Ordinal), "Message: " + status.LastAttempt?.Message);
            check(status.Files.Count == 0, "A damaged copy must not count as a backup.");
            check(await world.ExecuteAsync("SELECT DB_ID(@n)", ("@n", broken.InitialCatalog + SqlServerBackupRestoreService.TestDatabaseSuffix)) is DBNull, "The temporary database must be dropped.");
        }
        finally
        {
            await TestServer.DropDatabaseAsync(broken.ConnectionString);
        }
    }

    private async Task Schedule()
    {
        using var folder = new TemporaryFolder();
        var clock = new ManualClock();
        DatabaseBackupJob job = Job(folder.Path, clock);
        check(job.GetStatus().NextAt == clock.GetUtcNow(), "Without a copy it is due now.");
        check(await job.RunDueAsync(CancellationToken.None) && !await job.RunDueAsync(CancellationToken.None), "Once, then not again.");
        clock.Advance(TimeSpan.FromHours(23));
        check(!await Job(folder.Path, clock).RunDueAsync(CancellationToken.None), "A restarted server must read the age from the files.");
        File.WriteAllText(Path.Combine(folder.Path, FileName(clock.GetUtcNow().AddDays(400))), "x");
        clock.Advance(TimeSpan.FromHours(2));
        check(await job.RunDueAsync(CancellationToken.None), "A file from the future must not stop the backups.");
        check(!await job.RunDueAsync(CancellationToken.None), "And must not repeat them without end.");

        check(job.RequestNow() is { } refused && refused.Contains("một phút", StringComparison.Ordinal), "Twice within a minute is refused.");
        clock.Advance(TimeSpan.FromMinutes(2));
        check(job.RequestNow() is null && job.GetStatus().IsRunning && job.RequestNow() is not null, "One request is taken, the second refused.");
        check(await job.RunDueAsync(CancellationToken.None) && !job.GetStatus().IsRunning, "The request does not wait for the interval.");

        var off = new DatabaseBackupJob(world.Connection, new BackupOptions(), clock);
        await off.RunAsync(CancellationToken.None);
        check(!off.GetStatus().IsEnabled && off.RequestNow() is not null && !await off.RunDueAsync(CancellationToken.None), "Without a folder nothing runs.");
    }

    private async Task Failure()
    {
        using var folder = new TemporaryFolder();
        var clock = new ManualClock();
        string good = Path.Combine(folder.Path, FileName(clock.GetUtcNow().AddDays(-40)));
        File.WriteAllText(good, "x");
        string blocked = Path.Combine(folder.Path, _database + "_dang-tao.bak");
        Directory.CreateDirectory(blocked);
        DatabaseBackupJob job = Job(folder.Path, clock);
        check(await job.RunDueAsync(CancellationToken.None), "It must be tried.");
        BackupStatus status = job.GetStatus();
        check(status.LastAttempt is { Succeeded: false } failed && failed.Message.StartsWith("Không sao lưu được", StringComparison.Ordinal), "Message: " + status.LastAttempt?.Message);
        check(!status.LastAttempt!.Message.Contains(world.Connection, StringComparison.Ordinal) && status.Files.Count == 1 && File.Exists(good), "The old copy must stay.");
        HealthItem item = Item(await Checks(job, clock: clock).RunAsync(CancellationToken.None), "BACKUP");
        check(item.Level == HealthLevels.Critical && item.Message.Contains("Bản gần nhất", StringComparison.Ordinal), "Health: " + item);

        check(!await job.RunDueAsync(CancellationToken.None), "Not again at once.");
        clock.Advance(TimeSpan.FromMinutes(61));
        Directory.Delete(blocked);
        check(await job.RunDueAsync(CancellationToken.None) && job.GetStatus().LastAttempt!.Succeeded, "One hour later it works.");
        check(Item(await Checks(job, clock: clock).RunAsync(CancellationToken.None), "BACKUP").Level == HealthLevels.Good, "Health must be good again.");

        DatabaseBackupJob noDatabase = new(NoDatabase, new BackupOptions { Directory = folder.Path }, clock);
        await noDatabase.RunDueAsync(CancellationToken.None);
        check(noDatabase.GetStatus().LastAttempt is { Succeeded: false }, "Without SQL Server it must fail, not crash.");

        // The server is closed in the middle of a backup.
        using var stop = new CancellationTokenSource();
        clock.Advance(TimeSpan.FromMinutes(2));
        check(job.RequestNow() is null, "Requested.");
        Task running = job.RunAsync(stop.Token);
        while (!File.Exists(Path.Combine(folder.Path, _database + "_dang-tao.bak")) && !running.IsCompleted) await Task.Delay(5);
        stop.Cancel();
        try { await running; check(false, "It must end as cancelled."); } catch (OperationCanceledException) { }
        check(await world.ExecuteAsync("SELECT DB_ID(@n)", ("@n", _database + SqlServerBackupRestoreService.TestDatabaseSuffix)) is DBNull, "Nothing may be left when the server is closed.");
    }

    private async Task BackupOverTcp()
    {
        using var folder = new TemporaryFolder();
        await using var server = await TestServer.StartAsync(world, backups: new BackupOptions { Directory = folder.Path });
        await using RawClient admin = await server.AdministratorAsync(password);
        HealthReport before = await admin.SendAsync<HealthReport>(NetworkMessageTypes.AdminHealthGet, new { });
        check(before.Backup is { IsEnabled: true, Files.Count: 0 } && before.Activity is { ConnectedMachines: 1, Connections: 1 }, "Report: " + before);

        var started = await admin.SendAsync<AdminResult<BackupStatus>>(NetworkMessageTypes.AdminBackupNow, new { });
        var second = await admin.SendAsync<AdminResult<BackupStatus>>(NetworkMessageTypes.AdminBackupNow, new { });
        check(started is { IsSuccess: true, Value.IsRunning: true } && second is { IsSuccess: false, ErrorCode: "BACKUP_NOT_STARTED" }, $"{started} {second}");
        HealthReport after = before;
        for (int i = 0; i < 100 && after.Backup.LastAttempt is null; i++)
        {
            await Task.Delay(200);
            after = await admin.SendAsync<HealthReport>(NetworkMessageTypes.AdminHealthGet, new { });
        }

        check(after.Backup is { IsRunning: false, Files.Count: 1, LastAttempt.RestoreTested: true }, "Result: " + after.Backup.LastAttempt);
        after = await admin.SendAsync<HealthReport>(NetworkMessageTypes.AdminHealthGet, new { });
        check(Item(after.Items, "BACKUP").Level == HealthLevels.Good, "The new copy must be seen at once: " + Item(after.Items, "BACKUP"));
        check(Convert.ToInt32(await world.ExecuteAsync("SELECT COUNT(*) FROM dbo.NHAT_KY_QUAN_TRI WHERE HanhDong = @a AND ThanhCong = 1 AND MayNguon = 'QUAY-CU'", ("@a", NetworkMessageTypes.AdminBackupNow))) == 1, "Who started it must be in the log.");

        await using RawClient stranger = await server.ConnectMachineAsync("MAY-CU");
        foreach (string type in new[] { NetworkMessageTypes.AdminHealthGet, NetworkMessageTypes.AdminBackupNow })
            check(await stranger.ErrorAsync(type, new { }) == "ADMIN_AUTHORIZATION_REQUIRED", type + " must need an administrator.");
    }

    private async Task Levels()
    {
        // Far ahead, so that what the other scenarios left in the database is long over.
        var clock = new ManualClock();
        clock.Advance(TimeSpan.FromDays(400));
        var metrics = new ServerMetrics(clock);
        DatabaseBackupJob off = new(world.Connection, new BackupOptions(), clock);
        async Task<HealthItem> Look(string key, HealthLimits? limits = null, DateTimeOffset? certificate = null) =>
            Item(await Checks(off, limits, certificate, metrics, clock).RunAsync(CancellationToken.None), key);

        IReadOnlyList<HealthItem> items = await Checks(off, certificate: clock.GetUtcNow().AddDays(60), metrics: metrics, clock: clock).RunAsync(CancellationToken.None);
        check(items.All(item => (item.Level == HealthLevels.Good) == (item.Key != "BACKUP")), "Only the missing backup is a warning: " + string.Join('\n', items));
        check(items[0].Key == "DATABASE" && items.Select(item => item.Key).Distinct().Count() == items.Count, "Every item once, SQL Server first.");
        check((await Checks(off).RunAsync(CancellationToken.None)).All(item => item.Key != "CERTIFICATE"), "No certificate, no item.");

        DateTimeOffset now = clock.GetUtcNow();
        check((await Look("CERTIFICATE", certificate: now.AddDays(20))).Level == HealthLevels.Warning, "20 days left.");
        check((await Look("CERTIFICATE", certificate: now.AddDays(-1))).Level == HealthLevels.Critical, "Expired.");
        string disk = items.First(item => item.Key.StartsWith("DISK_", StringComparison.Ordinal)).Key;
        check((await Look(disk, new HealthLimits { WarningFreeGigabytes = 1e9 })).Level == HealthLevels.Warning, "Little space.");
        check((await Look(disk, new HealthLimits { CriticalFreeGigabytes = 1e9 })).Level == HealthLevels.Critical, "No space.");
        check((await Look("DATABASE", new HealthLimits { SlowDatabase = TimeSpan.Zero })).Level == HealthLevels.Warning, "Slow database.");

        for (int i = 0; i < 19; i++) metrics.RequestServed(TimeSpan.FromSeconds(3));
        check((await Look("SPEED")).Level == HealthLevels.Good, "Too few requests to judge.");
        metrics.RequestServed(TimeSpan.FromSeconds(5));
        check((await Look("SPEED")).Level == HealthLevels.Warning && metrics.Snapshot(0) is { Requests: 20, SlowestMilliseconds: 5000, AverageMilliseconds: 3100 }, "Slow answers: " + metrics.Snapshot(0));
        clock.Advance(TimeSpan.FromMinutes(6));
        check((await Look("SPEED")).Level == HealthLevels.Good && metrics.Snapshot(0).Requests == 0, "Old requests must be forgotten.");

        await world.ExecuteAsync("INSERT dbo.PHIEN_SU_DUNG (MaMay, MaTK, ThoiGianBatDau, ThoiGianKetThuc, DonGiaGioApDung, TrangThai, LyDoKetThuc) " +
            "SELECT m.MaMay, a.MaTK, DATEADD(MINUTE, -30, @t), @t, 10000, N'KetThuc', N'MatKetNoi' FROM dbo.MAY_TINH m, dbo.TAI_KHOAN a WHERE m.TenMay = 'MAY-CU' AND a.TenDangNhap = 'khach-cu'",
            ("@t", clock.GetUtcNow().UtcDateTime));
        HealthItem lost = await Look("LOST_MACHINES");
        check(lost.Level == HealthLevels.Warning && lost.Message.Contains("MAY-CU", StringComparison.Ordinal), "Lost machine: " + lost);
        await world.ExecuteAsync("INSERT dbo.NHAT_KY_QUAN_TRI (MaAdmin, HanhDong, LoaiDoiTuong, ThanhCong, MoTa, ThoiDiem) " +
            "SELECT MaTK, x.a, 'Computer', x.ok, N'thử', @t FROM dbo.TAI_KHOAN, (VALUES ('AUTH_LOGIN', 0), ('AUTH_LOGIN', 0), ('AUTH_LOGIN', 0), ('AUTH_STEP_UP', 0), ('AUTH_LOGIN', 1), ('ADMIN_TOP_UP', 0)) x(a, ok) WHERE TenDangNhap = 'quantri'",
            ("@t", clock.GetUtcNow().UtcDateTime));
        check((await Look("ADMINISTRATOR_LOGIN")).Level == HealthLevels.Good && (await Look("ADMINISTRATOR_LOGIN", new HealthLimits { FailedLogins = 4 })).Level == HealthLevels.Warning, "Four failed logins, nothing else counts.");
        clock.Advance(TimeSpan.FromMinutes(16));
        check((await Look("LOST_MACHINES")).Level == HealthLevels.Good && (await Look("ADMINISTRATOR_LOGIN")).Message.StartsWith("0 lần", StringComparison.Ordinal), "Both are over after a quarter of an hour.");

        await world.ExecuteAsync("INSERT dbo.DICH_VU (TenDV, LoaiDV, DonViTinh, DonGia, SoLuongTon, MucTonChuan) VALUES " +
            "(N'Nước suối', N'SanPham', N'chai', 10000, 0, 1), (N'Mì ly', N'SanPham', N'ly', 15000, 1, 10), (N'Trà', N'SanPham', N'ly', 15000, 2147483647, 10)");
        HealthItem stock = await Look("STOCK");
        check(stock.Level == HealthLevels.Warning && stock.Message.Contains("Nước suối", StringComparison.Ordinal) && !stock.Message.Contains("Mì ly", StringComparison.Ordinal), "Stock: " + stock);

        await using var server = await TestServer.StartAsync(world);
        string current = metrics.Snapshot(0).ProgramVersion;
        await using RawClient same = await server.ConnectAsync();
        await same.GreetAsync(current);
        await same.HandshakeAsync("QUAY-CU", world.KeyOf("QUAY-CU"));
        check(Item((await server.Health.GetAsync(CancellationToken.None)).Items, "CLIENT_VERSION").Level == HealthLevels.Good, "The same version is good.");
        await using RawClient old = await server.ConnectMachineAsync("MAY-CU", greet: false);
        await server.Health.RefreshAsync(CancellationToken.None);
        HealthReport report = await server.Health.GetAsync(CancellationToken.None);
        HealthItem versions = Item(report.Items, "CLIENT_VERSION");
        check(versions.Level == HealthLevels.Warning && versions.Message.Contains("MAY-CU (bản cũ)", StringComparison.Ordinal) && report.Activity.ConnectedMachines == 2, "Versions: " + versions);
    }

    private async Task WithoutDatabase()
    {
        await using var server = await TestServer.StartAsync(world, healthDatabase: NoDatabase);
        await using RawClient admin = await server.AdministratorAsync(password);
        HealthReport report = await admin.SendAsync<HealthReport>(NetworkMessageTypes.AdminHealthGet, new { });
        check(report.Level == HealthLevels.Critical && report.Items[0] is { Key: "DATABASE", Level: HealthLevels.Critical }, "Report: " + report.Items[0]);
        check(report.Items.All(item => item.Key is not ("STOCK" or "LOST_MACHINES" or "ADMINISTRATOR_LOGIN")), "What was not read must not look good.");
        check(!report.Items[0].Message.Contains("KhongCo", StringComparison.Ordinal) && !report.Items[0].Message.Contains("127.0.0.1", StringComparison.Ordinal), "The connection string must stay on the server.");
        check((await admin.HeartbeatAsync()).ComputerId > 0, "The connection must live on.");
    }

    private async Task Alerts()
    {
        var clock = new ManualClock();
        var metrics = new ServerMetrics(clock);
        DatabaseBackupJob off = new(world.Connection, new BackupOptions(), clock);
        var connections = new MachineConnectionRegistry(clock);
        DateTimeOffset end = clock.GetUtcNow().AddDays(31);
        var monitor = new HealthMonitor(Checks(off, certificate: end, metrics: metrics, clock: clock), off, metrics, connections, timeProvider: clock);
        async Task<HealthReport> Later(double days)
        {
            clock.Advance(TimeSpan.FromDays(days));
            return await monitor.GetAsync(CancellationToken.None);
        }

        string[] Certificate(HealthReport report) => [.. report.Alerts.Where(alert => alert.Name == "Chứng thư TLS").Select(alert => alert.Level)];
        HealthReport first = await Later(0);
        check(Certificate(first).Length == 0 && first.Alerts.Any(alert => alert.Name == "Sao lưu CSDL"), "Only what is wrong at the start is told.");
        clock.Advance(TimeSpan.FromSeconds(1));
        check((await monitor.GetAsync(CancellationToken.None)).CheckedAt == first.CheckedAt, "A report of one second ago is good enough.");
        check(Certificate(await Later(2)).SequenceEqual([HealthLevels.Warning]), "29 days left: one alert.");
        check(Certificate(await Later(1)).SequenceEqual([HealthLevels.Warning]), "28 days left: not told again.");
        HealthReport last = await Later(40);
        check(Certificate(last).SequenceEqual([HealthLevels.Critical, HealthLevels.Warning]) && last.Level == HealthLevels.Critical, "Expired: told, newest first.");
        check(last.Alerts.Zip(last.Alerts.Skip(1)).All(pair => pair.First.At >= pair.Second.At), "Newest first.");
    }

    private async Task Mail()
    {
        var clock = new ManualClock();
        var sent = new List<string>();
        bool broken = false;
        var mailer = new AlertMailer((subject, text, _) =>
        {
            if (broken) throw new IOException("mail server is off");
            sent.Add(subject + "\n" + text);
            return Task.CompletedTask;
        }, clock);
        async Task<int> After(double seconds, string level)
        {
            clock.Advance(TimeSpan.FromSeconds(seconds));
            var item = new HealthItem("DATABASE", "SQL Server", level, "thử");
            var activity = new ServerActivity("1", clock.GetUtcNow(), 0, 0, 0, 0, 0, 5);
            var backup = new BackupStatus(false, null, 24, 14, false, null, null, []);
            await mailer.UpdateAsync(new HealthReport(clock.GetUtcNow(), level, [item], [], activity, backup), CancellationToken.None);
            return sent.Count;
        }

        check(await After(0, HealthLevels.Critical) == 0 && await After(30, HealthLevels.Good) == 0, "Half a minute is not worth a mail.");
        await After(30, HealthLevels.Critical);
        check(await After(30, HealthLevels.Critical) == 0 && await After(30, HealthLevels.Critical) == 1, "A minute is.");
        check(sent[0].Contains("lỗi nghiêm trọng", StringComparison.Ordinal) && sent[0].Contains("SQL Server: thử", StringComparison.Ordinal), sent[0]);
        check(await After(3600, HealthLevels.Critical) == 1, "Told once.");
        check(await After(30, HealthLevels.Warning) == 2 && sent[1].Contains("đã hết", StringComparison.Ordinal), "And that it is over.");
        await After(30, HealthLevels.Critical);
        check(await After(60, HealthLevels.Critical) == 2, "Back within minutes: no flood.");
        check(await After(1800, HealthLevels.Critical) == 3, "Half an hour later it is told again.");

        broken = true;
        check(await After(30, HealthLevels.Good) == 3, "The mail server is off.");
        broken = false;
        check(await After(30, HealthLevels.Good) == 3 && await After(300, HealthLevels.Good) == 4, "Tried again after five minutes.");
        const string setting = "NETCAFE_ALERT_EMAIL";
        check(AlertMailer.FromEnvironment(null!) is null, "Off unless an address is configured.");
        try
        {
            Environment.SetEnvironmentVariable(setting, "quan-tri@example.test");
            check(AlertMailer.FromEnvironment(null!) is not null, "On with an address.");
            Environment.SetEnvironmentVariable(setting, "khong phai email");
            AlertMailer.FromEnvironment(null!);
            check(false, "A wrong address must stop the start.");
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith(setting, StringComparison.Ordinal)) { }
        finally
        {
            Environment.SetEnvironmentVariable(setting, null);
        }
    }

    private DatabaseBackupJob Job(string folder, TimeProvider clock) =>
        new(world.Connection, new BackupOptions { Directory = folder }, clock);

    private HealthChecks Checks(
        DatabaseBackupJob job,
        HealthLimits? limits = null,
        DateTimeOffset? certificate = null,
        ServerMetrics? metrics = null,
        TimeProvider? clock = null) =>
        new(world.Connection, job, metrics ?? new ServerMetrics(clock), new MachineConnectionRegistry(TimeProvider.System),
            certificate, limits ?? new HealthLimits(), clock ?? TimeProvider.System);

    private static HealthItem Item(IEnumerable<HealthItem> items, string key) =>
        items.SingleOrDefault(item => item.Key == key) ?? throw new InvalidOperationException("No item " + key);

    private string FileName(DateTimeOffset time, string? database = null) =>
        $"{database ?? _database}_{time.ToLocalTime():yyyyMMdd-HHmmss}.bak";

    private sealed class TemporaryFolder : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("NetCafeManager-SaoLuu-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
