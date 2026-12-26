using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Operations;

namespace NetCafeManager.Client.Pages;

/// <summary>Tab Sức khỏe Server, và dải cảnh báo hiện trên mọi tab khi Server có vấn đề.</summary>
internal sealed partial class AdminDashboardControl
{
    private const int HealthPollMilliseconds = 30_000;
    private const int BackupPollMilliseconds = 3_000;
    private const string NotLoadedText = "Chưa tải tình trạng Server";

    private readonly DataGridView _healthItems = CreateGrid();
    private readonly Label _healthSummary = new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4, 2, 4, 8), Text = NotLoadedText };
    private readonly Button _healthBanner = new()
    {
        Dock = DockStyle.Top, Height = 34, Visible = false, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
        TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false,
        Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), AccessibleName = "Cảnh báo sức khỏe Server"
    };
    private readonly System.Windows.Forms.Timer _healthTimer = new() { Interval = HealthPollMilliseconds };
    private HealthReport? _health;
    private bool _healthPolling;
    private bool _waitingForBackup;

    private TabPage BuildHealthTab()
    {
        ConfigureColumns(_healthItems, ("Name", "Mục kiểm tra", 170), ("Level", "Mức", 85), ("Message", "Chi tiết", 520));
        _healthItems.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        _healthItems.Columns["Message"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        var body = new Panel { Dock = DockStyle.Fill };
        body.Controls.Add(_healthItems);
        body.Controls.Add(_healthSummary);
        var page = CreateTab("Sức khỏe Server", body, ("Làm mới", LoadHealthAsync), ("Sao lưu ngay", BackUpNowAsync),
            ("Các bản sao lưu", ShowBackupsAsync), ("Lịch sử cảnh báo", ShowAlertsAsync));
        _healthBanner.FlatAppearance.BorderSize = 0;
        _healthBanner.Click += (_, _) => _tabs.SelectedTab = page;
        _healthTimer.Tick += async (_, _) => await PollHealthAsync();
        return page;
    }

    private void ClearHealth()
    {
        _healthTimer.Stop();
        _health = null;
        _waitingForBackup = false;
        _healthItems.Rows.Clear();
        _healthSummary.Text = NotLoadedText;
        _healthBanner.Visible = false;
    }

    private void StartHealthPolling()
    {
        _healthTimer.Interval = HealthPollMilliseconds;
        _healthTimer.Start();
        _ = PollHealthAsync();
    }

    // Chạy ngầm: lỗi mạng đã có phần kết nối lại báo, và Server bản cũ không có lệnh này.
    private async Task PollHealthAsync()
    {
        if (_session is not { } session || _healthPolling) return;
        _healthPolling = true;
        try
        {
            _operationToken.Value = session.Token;
            await LoadHealthAsync();
        }
        catch (Exception)
        {
            // Lần sau hỏi lại.
        }
        finally
        {
            _healthPolling = false;
        }
    }

    private async Task LoadHealthAsync() =>
        ShowHealth(await SendAsync<HealthReport>(NetworkMessageTypes.AdminHealthGet, new { }));

    private void ShowHealth(HealthReport report)
    {
        _health = report;
        ServerActivity activity = report.Activity;
        BackupStatus backup = report.Backup;
        _healthSummary.Text =
            $"Server {activity.ProgramVersion}, chạy từ {LocalTime(activity.StartedAt)}  |  Máy đang nối: {activity.ConnectedMachines:N0}  |  Kết nối: {activity.Connections:N0}\n" +
            $"{activity.WindowMinutes} phút qua: {activity.Requests:N0} yêu cầu, trung bình {activity.AverageMilliseconds:N0} ms, lâu nhất {activity.SlowestMilliseconds:N0} ms\n" +
            $"{BackupText(backup)}\nKiểm tra lúc: {LocalTime(report.CheckedAt)}";
        SetRows(_healthItems, report.Items, x => x.Key, x => [x.Name, HealthLevelText(x.Level), x.Message], x => HealthColor(x.Level));

        var problems = report.Items.Where(x => x.Level != HealthLevels.Good).OrderByDescending(x => x.Level == HealthLevels.Critical).ToList();
        if (problems.Count > 0)
        {
            bool critical = problems[0].Level == HealthLevels.Critical;
            _healthBanner.BackColor = ClientDashboardControl.WarningBackColor(critical);
            _healthBanner.ForeColor = ClientDashboardControl.WarningForeColor(critical);
            _healthBanner.Text = $"{HealthLevelText(problems[0].Level)}: {problems[0].Name}. {problems[0].Message}" +
                (problems.Count > 1 ? $" (và {problems.Count - 1} mục khác)" : "");
        }
        _healthBanner.Visible = problems.Count > 0;

        // Đang sao lưu thì hỏi nhanh hơn, để thấy kết quả ngay khi xong.
        int interval = backup.IsRunning ? BackupPollMilliseconds : HealthPollMilliseconds;
        if (_healthTimer.Interval != interval) _healthTimer.Interval = interval;
        if (_waitingForBackup && !backup.IsRunning && backup.LastAttempt is { } done)
        {
            _waitingForBackup = false;
            _setStatus(done.Message, !done.Succeeded);
        }
    }

    private static string BackupText(BackupStatus backup)
    {
        if (!backup.IsEnabled) return "Sao lưu tự động: chưa bật trên máy chủ";
        string text = $"Sao lưu tự động: mỗi {backup.IntervalHours} giờ, giữ {backup.KeepDays} ngày";
        if (backup.IsRunning) text += ", đang chạy";
        else if (backup.NextAt is { } next) text += $", lần tới {LocalTime(next)}";
        return backup.LastAttempt is { } last ? $"{text}\nLần gần nhất ({LocalTime(last.FinishedAt)}): {last.Message}" : text;
    }

    private async Task BackUpNowAsync()
    {
        var result = await SendAsync<AdminResult<BackupStatus>>(NetworkMessageTypes.AdminBackupNow, new { });
        EnsureSuccess(result.IsSuccess, result.Message);
        _waitingForBackup = true;
        _setStatus(result.Message, false);
        await LoadHealthAsync();
    }

    private async Task ShowBackupsAsync()
    {
        await LoadHealthAsync();
        BackupStatus backup = _health!.Backup;
        EnsureSuccess(backup.IsEnabled, "Máy chủ chưa bật sao lưu tự động.");
        var grid = CreateGrid();
        ConfigureColumns(grid, ("Name", "Tên tệp", 330), ("At", "Thời điểm", 150), ("Size", "Dung lượng", 100));
        SetRows(grid, backup.Files, x => x.Name, x => [x.Name, LocalTime(x.CreatedAt), $"{x.Bytes / 1048576.0:N1} MB"]);
        ShowList("Các bản sao lưu CSDL", $"Thư mục trên máy chủ: {backup.Directory}\n" +
            "Chỉ liệt kê bản đã qua kiểm tra. Hãy chép định kỳ sang ổ đĩa khác. Phục hồi thực hiện trên máy chủ, theo tài liệu sao lưu.", grid);
    }

    private async Task ShowAlertsAsync()
    {
        await LoadHealthAsync();
        var grid = CreateGrid();
        ConfigureColumns(grid, ("At", "Thời điểm", 140), ("Name", "Mục kiểm tra", 170), ("Level", "Chuyển sang", 90), ("Message", "Chi tiết", 420));
        grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        grid.Columns["Message"]!.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        SetRows(grid, _health!.Alerts, x => (x.At, x.Name), x => [LocalTime(x.At), x.Name, HealthLevelText(x.Level), x.Message], x => HealthColor(x.Level));
        ShowList("Lịch sử cảnh báo", "Mỗi dòng là một lần đổi mức, tính từ khi Server khởi động.", grid);
    }

    private void ShowList(string title, string note, DataGridView grid)
    {
        using var dialog = new Form
        {
            Text = title, StartPosition = FormStartPosition.CenterParent, AutoScaleMode = AutoScaleMode.Font, Font = Font,
            ClientSize = new Size(900, 460), MinimumSize = new Size(560, 320), MinimizeBox = false, ShowInTaskbar = false, Padding = new Padding(10)
        };
        dialog.Controls.Add(grid);
        dialog.Controls.Add(new Label { Text = note, Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 8) });
        dialog.ShowDialog(FindForm());
    }

    private static string HealthLevelText(string level) => level switch
    {
        HealthLevels.Good => "Bình thường", HealthLevels.Critical => "Nghiêm trọng", _ => "Cảnh báo"
    };

    private static Color HealthColor(string level) => level switch
    {
        HealthLevels.Good => Color.Honeydew, HealthLevels.Critical => Color.FromArgb(254, 226, 226), _ => Color.FromArgb(254, 249, 195)
    };
}
