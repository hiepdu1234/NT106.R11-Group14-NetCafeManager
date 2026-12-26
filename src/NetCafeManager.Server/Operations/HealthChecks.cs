using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Networking;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Operations;

namespace NetCafeManager.Server.Operations;

/// <summary>From which value on something is worth telling the administrator.</summary>
internal sealed record HealthLimits
{
    internal TimeSpan DatabaseTimeout { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan SlowDatabase { get; init; } = TimeSpan.FromSeconds(1);
    internal double WarningFreeGigabytes { get; init; } = 5;
    internal double CriticalFreeGigabytes { get; init; } = 1;
    internal TimeSpan CertificateWarning { get; init; } = TimeSpan.FromDays(30);
    internal double SlowRequestMilliseconds { get; init; } = 1_000;

    /// <summary>With fewer requests the average says nothing.</summary>
    internal int MinimumRequests { get; init; } = 20;
    internal int FailedLogins { get; init; } = 5;

    /// <summary>How long a lost machine or a failed login is reported.</summary>
    internal TimeSpan Recently { get; init; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// Looks at everything once. Works without SQL Server too: what cannot be read then is left
/// out instead of being reported as good.
/// </summary>
internal sealed class HealthChecks(
    string connectionString,
    DatabaseBackupJob backups,
    ServerMetrics metrics,
    MachineConnectionRegistry connections,
    DateTimeOffset? certificateExpiresAt,
    HealthLimits limits,
    TimeProvider clock,
    LogFile? log = null)
{
    private const int NamesShown = 5;
    private const double Gigabyte = 1L << 30;
    private static readonly CultureInfo Vietnamese = CultureInfo.GetCultureInfo("vi-VN");

    // Waits shorter than the rest of the server does: the answer "SQL Server is down" must
    // come while the administrator still looks at the screen.
    private readonly DbContextOptions<NetCafeDbContext> _options =
        new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(
                new SqlConnectionStringBuilder(connectionString)
                {
                    ConnectTimeout = (int)limits.DatabaseTimeout.TotalSeconds,
                    ConnectRetryCount = 0
                }.ConnectionString,
                sql => sql.CommandTimeout((int)limits.DatabaseTimeout.TotalSeconds))
            .Options;

    internal async Task<IReadOnlyList<HealthItem>> RunAsync(CancellationToken cancellationToken)
    {
        (List<HealthItem> stored, string? databaseFile) = await CheckDatabaseAsync(cancellationToken);
        return
        [
            stored[0],
            .. CheckDisks(databaseFile),
            CheckBackups(),
            .. CheckLog(),
            .. CheckCertificate(),
            CheckSpeed(),
            CheckPrograms(),
            .. stored.Skip(1)
        ];
    }

    private async Task<(List<HealthItem> Items, string? DatabaseFile)> CheckDatabaseAsync(
        CancellationToken cancellationToken)
    {
        const string key = "DATABASE", name = "SQL Server";
        try
        {
            await using var db = new NetCafeDbContext(_options);
            var elapsed = Stopwatch.StartNew();
            // Null when SQL Server runs on another computer, whose disks cannot be seen here.
            string? file = (await db.Database.SqlQuery<string?>(
                $"""
                SELECT CASE WHEN UPPER(CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS nvarchar(128))) =
                                 UPPER({Environment.MachineName})
                            THEN physical_name END AS Value
                FROM sys.database_files WHERE file_id = 1
                """).ToListAsync(cancellationToken)).SingleOrDefault();
            elapsed.Stop();

            string answered = $"Trả lời sau {Number(elapsed.Elapsed.TotalMilliseconds)} ms";
            var items = new List<HealthItem>
            {
                elapsed.Elapsed < limits.SlowDatabase
                    ? new(key, name, HealthLevels.Good, answered + ".")
                    : new(key, name, HealthLevels.Warning, answered + ", chậm hơn bình thường.")
            };
            DateTime since = (clock.GetUtcNow() - limits.Recently).UtcDateTime;
            items.Add(await CheckLostMachinesAsync(db, since, cancellationToken));
            items.Add(await CheckAdministratorLoginsAsync(db, since, cancellationToken));
            items.Add(await CheckStockAsync(db, cancellationToken));
            return (items, file);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            string reason = ex switch
            {
                SqlException { Number: -2 } => $"không trả lời trong {limits.DatabaseTimeout.TotalSeconds:0} giây",
                SqlException sql => $"SQL {sql.Number}",
                _ => ex.GetType().Name
            };
            return ([new HealthItem(
                key,
                name,
                HealthLevels.Critical,
                $"Không đọc được CSDL ({reason}). Khách có thể không đăng nhập, mở phiên hay mua hàng được.")], null);
        }
    }

    private async Task<HealthItem> CheckLostMachinesAsync(
        NetCafeDbContext db,
        DateTime since,
        CancellationToken cancellationToken)
    {
        List<string> names = await db.UsageSessions
            .Where(session => session.EndReason == TcpServer.ConnectionLostReason && session.EndedAtUtc >= since)
            .Select(session => session.Computer.Name)
            .Distinct()
            .OrderBy(machine => machine)
            .ToListAsync(cancellationToken);
        return Item(
            "LOST_MACHINES",
            "Máy mất kết nối khi có khách",
            names.Count > 0,
            $"{names.Count} máy trong {limits.Recently.TotalMinutes:0} phút qua: {Names(names)}.",
            $"Không có máy nào trong {limits.Recently.TotalMinutes:0} phút qua.");
    }

    private async Task<HealthItem> CheckAdministratorLoginsAsync(
        NetCafeDbContext db,
        DateTime since,
        CancellationToken cancellationToken)
    {
        int failed = await db.AdministrativeAudits.CountAsync(
            audit => !audit.Succeeded && audit.Action.StartsWith("AUTH_") && audit.CreatedAtUtc >= since,
            cancellationToken);
        string count = $"{failed} lần sai trong {limits.Recently.TotalMinutes:0} phút qua";
        return Item(
            "ADMINISTRATOR_LOGIN",
            "Đăng nhập quản trị",
            failed >= limits.FailedLogins,
            count + ". Hãy xem tab Nhật ký quản trị để biết từ máy nào.",
            count + ".");
    }

    private static async Task<HealthItem> CheckStockAsync(NetCafeDbContext db, CancellationToken cancellationToken)
    {
        // The same rule as "Sắp hết" in the inventory.
        List<string> names = await db.ServiceItems
            .Where(item => item.Type == ServiceItemTypes.Product &&
                           (long?)item.StockQuantity * 10 < item.ReferenceStockQuantity)
            .OrderBy(item => item.StockQuantity)
            .ThenBy(item => item.Name)
            .Select(item => item.Name)
            .ToListAsync(cancellationToken);
        return Item(
            "STOCK",
            "Tồn kho",
            names.Count > 0,
            $"{names.Count} mặt hàng còn dưới 10% mức chuẩn: {Names(names)}.",
            "Không có mặt hàng nào sắp hết.");
    }

    private List<HealthItem> CheckDisks(string? databaseFile)
    {
        var items = new List<HealthItem>();
        IEnumerable<string> roots = new[] { databaseFile, backups.Directory, log?.GetStatus().Directory, AppContext.BaseDirectory }
            .Select(Path.GetPathRoot)
            .OfType<string>()
            .Where(root => root.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (string root in roots)
        {
            try
            {
                double free = new DriveInfo(root).AvailableFreeSpace / Gigabyte;
                string level = free < limits.CriticalFreeGigabytes ? HealthLevels.Critical
                    : free < limits.WarningFreeGigabytes ? HealthLevels.Warning
                    : HealthLevels.Good;
                items.Add(new HealthItem(
                    "DISK_" + root,
                    "Ổ đĩa " + (root.Length > 1 ? root.TrimEnd('\\', '/') : root),
                    level,
                    $"Còn trống {free.ToString("N1", Vietnamese)} GB" +
                    (level == HealthLevels.Good ? "." : ", cần dọn bớt. Ổ đầy thì CSDL ngừng ghi.")));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A network folder has no drive to ask; an unplugged one shows in the backups.
            }
        }

        return items;
    }

    private HealthItem CheckBackups()
    {
        const string key = "BACKUP", name = "Sao lưu CSDL";
        BackupStatus status = backups.GetStatus();
        if (!status.IsEnabled)
        {
            return new HealthItem(key, name, HealthLevels.Warning,
                "Chưa bật sao lưu tự động (NETCAFE_BACKUP_DIRECTORY).");
        }

        BackupFile? newest = status.Files.FirstOrDefault();
        string last = newest is null
            ? "Chưa có bản sao nào."
            : $"Bản gần nhất: {Local(newest.CreatedAt)}.";
        bool overdue = newest is null ||
            clock.GetUtcNow() - newest.CreatedAt > TimeSpan.FromHours(2 * status.IntervalHours);
        return status switch
        {
            // Being repaired at this moment, so never more than a warning.
            { IsRunning: true } => new(key, name, overdue ? HealthLevels.Warning : HealthLevels.Good,
                "Đang sao lưu. " + last),
            { LastAttempt: { Succeeded: false } failed } => new(key, name,
                overdue ? HealthLevels.Critical : HealthLevels.Warning,
                $"{failed.Message} {last}"),
            _ when newest is null => new(key, name, HealthLevels.Warning, last),
            _ when overdue => new(key, name, HealthLevels.Critical, "Quá hạn sao lưu. " + last),
            { LastAttempt.RestoreTested: false } => new(key, name, HealthLevels.Warning,
                last + " Chưa phục hồi thử được vì tài khoản SQL không có quyền tạo CSDL."),
            _ => new(key, name, HealthLevels.Good, last)
        };
    }

    // Switched off is a choice, not a fault: then there is no item.
    private IEnumerable<HealthItem> CheckLog()
    {
        if (log?.GetStatus() is not { } status)
        {
            yield break;
        }

        const string key = "LOG", name = "Log của Server";
        yield return status switch
        {
            { Problem: { } problem } => new(key, name, HealthLevels.Warning,
                $"Không ghi được log: {problem} ({status.Directory}). Server vẫn chạy và tự thử lại."),
            { LastDroppedAt: { } at } when clock.GetUtcNow() - at < limits.Recently => new(key, name, HealthLevels.Warning,
                $"Đã bỏ bớt dòng log trong {limits.Recently.TotalMinutes:0} phút qua vì có quá nhiều sự kiện hoặc ổ đĩa ghi không kịp."),
            _ => new(key, name, HealthLevels.Good,
                $"Đang ghi vào {status.Directory}, giữ {status.KeepDays} ngày, hiện có " +
                $"{(Math.Ceiling(status.Bytes / (double)(1 << 20) * 10) / 10).ToString("N1", Vietnamese)} MB.")
        };
    }

    private IEnumerable<HealthItem> CheckCertificate()
    {
        if (certificateExpiresAt is not { } end)
        {
            yield break;
        }

        TimeSpan left = end - clock.GetUtcNow();
        string day = end.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        yield return left <= TimeSpan.Zero
            ? new("CERTIFICATE", "Chứng thư TLS", HealthLevels.Critical,
                $"Đã hết hạn từ {day}. Máy trạm không kết nối được cho tới khi thay chứng thư.")
            : left < limits.CertificateWarning
                ? new("CERTIFICATE", "Chứng thư TLS", HealthLevels.Warning,
                    $"Hết hạn ngày {day}. Hãy thay trước ngày đó để máy trạm không mất kết nối.")
                : new("CERTIFICATE", "Chứng thư TLS", HealthLevels.Good, $"Còn hạn đến {day}.");
    }

    private HealthItem CheckSpeed()
    {
        ServerActivity activity = metrics.Snapshot(0);
        bool slow = activity.Requests >= limits.MinimumRequests &&
                    activity.AverageMilliseconds >= limits.SlowRequestMilliseconds;
        string average = $"Trung bình {Number(activity.AverageMilliseconds)} ms cho một yêu cầu";
        return Item("SPEED", "Tốc độ xử lý", slow, average + ", chậm hơn bình thường.", average + ".");
    }

    private HealthItem CheckPrograms()
    {
        string current = metrics.Snapshot(0).ProgramVersion;
        List<string> others = connections.ConnectedPrograms()
            .Where(machine => machine.Version != current)
            .Select(machine => $"{machine.Name} ({machine.Version ?? "bản cũ"})")
            .Order()
            .ToList();
        return Item(
            "CLIENT_VERSION",
            "Phiên bản trên máy trạm",
            others.Count > 0,
            $"{others.Count} máy khác bản {current} của Server: {Names(others)}.",
            $"Các máy đang nối đều dùng bản {current}.");
    }

    private static HealthItem Item(string key, string name, bool warn, string warning, string good) =>
        new(key, name, warn ? HealthLevels.Warning : HealthLevels.Good, warn ? warning : good);

    private static string Names(List<string> names) =>
        string.Join(", ", names.Take(NamesShown)) +
        (names.Count > NamesShown ? $" và {names.Count - NamesShown} nữa" : string.Empty);

    private static string Number(double value) => value.ToString("N0", Vietnamese);

    private static string Local(DateTimeOffset time) =>
        time.ToLocalTime().ToString("HH:mm dd/MM/yyyy", CultureInfo.InvariantCulture);
}
