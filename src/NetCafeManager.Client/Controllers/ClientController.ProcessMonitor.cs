using System.Diagnostics;
using NetCafeManager.Client.Dialogs;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Monitoring;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    private static readonly TimeSpan ViolationDialogCooldown = TimeSpan.FromSeconds(30);
    // Server chỉ đọc 20 kết quả đầu trong mỗi báo cáo.
    private const int MaxReportedActions = 20;

    private CancellationTokenSource? _processMonitorCancellation;
    private Task? _processMonitorTask;
    private readonly List<ReportedProcessAction> _pendingReportedActions = [];
    private readonly Dictionary<int, DateTimeOffset> _violationShownAt = [];
    private bool _violationDialogOpen;

    private void StartProcessMonitoring(IServerGateway source)
    {
        // Chỉ giám sát máy khách; không đóng chương trình trên máy của quản trị viên.
        if (_isClosing || !_machineVerified || _processMonitorTask is not null ||
            !ReferenceEquals(_client, source) || SelectedMode() != WorkstationMode.Client)
        {
            return;
        }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_applicationLifetime.Token);
        _processMonitorCancellation = cancellation;
        _processMonitorTask = RunProcessMonitoringAsync(source, cancellation.Token);
    }

    private async Task StopProcessMonitoringAsync()
    {
        CancellationTokenSource? cancellation = _processMonitorCancellation;
        Task? task = _processMonitorTask;
        _processMonitorCancellation = null;
        _processMonitorTask = null;
        if (cancellation is null) return;

        cancellation.Cancel();
        if (task is not null) await task;
        cancellation.Dispose();
    }

    private async Task RunProcessMonitoringAsync(IServerGateway source, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(ProcessMonitoringDefaults.ReportInterval, cancellationToken);
                if (_isClosing || !_machineVerified || !ReferenceEquals(_client, source) ||
                    source.State != ConnectionState.Connected)
                {
                    return;
                }

                List<RunningProcessItem> processes =
                    await Task.Run(CollectProcesses, cancellationToken);
                ReportedProcessAction[] actions =
                    _pendingReportedActions.Take(MaxReportedActions).ToArray();

                SessionResult<ProcessReportResponse> result;
                try
                {
                    result = await source.SendAsync<ProcessReportRequest, SessionResult<ProcessReportResponse>>(
                        NetworkMessageTypes.MachineProcessReport,
                        new ProcessReportRequest(DateTimeOffset.UtcNow, processes, actions),
                        cancellationToken);
                }
                catch (TimeoutException) when (source.State == ConnectionState.Connected)
                {
                    // Gateway đang bận; giữ kết quả đóng tiến trình để gửi ở nhịp sau.
                    continue;
                }

                _pendingReportedActions.RemoveRange(0, actions.Length);
                if (!result.IsSuccess || result.Value is not { Violations.Count: > 0 } response)
                {
                    continue;
                }

                foreach (DetectedProcessViolation violation in response.Violations)
                {
                    ReportedProcessAction? action = null;
                    if (violation.ShouldTerminate)
                    {
                        action = await Task.Run(() => TerminateBlockedProcess(violation), cancellationToken);
                        if (action is not null) _pendingReportedActions.Add(action);
                    }

                    ShowViolation(violation, action);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Đã dừng có chủ đích.
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Gateway đang được giải phóng.
        }
        catch (Exception ex)
        {
            // Server bản cũ không có lệnh này: ngừng giám sát, không làm phiền khách.
            Debug.WriteLine("Process monitoring stopped: " + ex.GetType().Name);
            if (source.State == ConnectionState.Disconnected)
                HandleHeartbeatFailure(source, ex);
        }
    }

    // Mỗi tên chương trình gửi một dòng, ưu tiên tiến trình có cửa sổ. Nhờ vậy giới hạn
    // số dòng không làm sót chương trình bị chặn khi máy chạy nhiều tiến trình trùng tên.
    private static List<RunningProcessItem> CollectProcesses()
    {
        var byName = new Dictionary<string, RunningProcessItem>(StringComparer.OrdinalIgnoreCase);
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id is 0 or 4) continue;
                    string name = ProtectedProcessNames.ToCanonicalProcessFileName(process.ProcessName);
                    if (name.Length == 0) continue;
                    string? title = process.MainWindowTitle;
                    if (string.IsNullOrWhiteSpace(title)) title = null;
                    if (!byName.TryGetValue(name, out RunningProcessItem? known) ||
                        known.WindowTitle is null && title is not null)
                    {
                        byName[name] = new RunningProcessItem(process.Id, name, title);
                    }
                }
                catch (Exception)
                {
                    // Tiến trình vừa thoát hoặc không cho phép đọc.
                }
            }
        }

        return byName.Values
            .OrderByDescending(item => item.WindowTitle is not null)
            .ThenBy(item => ProtectedProcessNames.IsProtected(item.ProcessName))
            .ThenBy(item => item.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Take(ProcessMonitoringDefaults.MaxProcessesPerReport)
            .ToList();
    }

    // Trả về null khi không có gì để đóng.
    internal static ReportedProcessAction? TerminateBlockedProcess(DetectedProcessViolation violation)
    {
        string name = ProtectedProcessNames.NormalizeExecutableName(violation.ProcessName);
        if (!violation.ShouldTerminate || ProtectedProcessNames.IsProtected(name)) return null;

        if (Environment.GetEnvironmentVariable("NETCAFE_DISABLE_PROCESS_KILL") == "1")
        {
            return new ReportedProcessAction(
                violation.BlockPolicyId, violation.ProcessName, false, "Đã tắt chức năng đóng chương trình.");
        }

        int sessionId;
        using (Process current = Process.GetCurrentProcess()) sessionId = current.SessionId;

        int found = 0, failed = 0;
        foreach (Process process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                try
                {
                    // Không đụng tới tiến trình của phiên Windows khác.
                    if (process.Id == Environment.ProcessId || process.SessionId != sessionId) continue;
                    found++;
                    process.Kill();
                    if (!process.WaitForExit(2000)) failed++;
                }
                catch (InvalidOperationException)
                {
                    // Tiến trình đã tự thoát.
                }
                catch (Exception)
                {
                    failed++;
                }
            }
        }

        return found == 0
            ? null
            : new ReportedProcessAction(violation.BlockPolicyId, violation.ProcessName, failed == 0);
    }

    private void ShowViolation(DetectedProcessViolation violation, ReportedProcessAction? action)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_isClosing || _violationDialogOpen || !_view.IsHandleCreated ||
            _violationShownAt.TryGetValue(violation.BlockPolicyId, out DateTimeOffset last) &&
            now - last < ViolationDialogCooldown)
        {
            return;
        }

        _violationDialogOpen = true;
        _violationShownAt[violation.BlockPolicyId] = now;
        string message = action switch
        {
            { Terminated: true } => $"{violation.WarningMessage}\n\nChương trình đã được đóng.",
            { Terminated: false } => $"{violation.WarningMessage}\n\nChưa đóng được chương trình. Hãy tự đóng ngay.",
            _ => violation.WarningMessage
        };
        try
        {
            // BeginInvoke để vòng giám sát không phải chờ khách đóng hộp thoại.
            _view.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (!_isClosing) ViolationWarningDialog.Show(_view, message);
                }
                finally
                {
                    _violationDialogOpen = false;
                    _violationShownAt[violation.BlockPolicyId] = DateTimeOffset.UtcNow;
                }
            }));
        }
        catch (InvalidOperationException)
        {
            _violationDialogOpen = false;
        }
    }
}
