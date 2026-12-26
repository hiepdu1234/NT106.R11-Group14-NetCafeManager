using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using NetCafeManager.Client.Networking;
using NetCafeManager.Client.Updates;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    private static readonly TimeSpan FirstUpdateCheck = TimeSpan.FromSeconds(5);
    // Người vừa gõ tên đăng nhập rồi dừng lại vẫn được coi là đang dùng máy.
    private static readonly TimeSpan TypingPause = TimeSpan.FromMinutes(1);

    private UpdateFolder? _updateFolder;
    private CancellationTokenSource? _updateCancellation;
    private Task? _updateTask;
    private readonly Stopwatch _sinceLoginTyping = new();

    /// <summary>Đang mở bản mới và chờ nó báo đã nối được Server.</summary>
    internal bool IsSwitchingProgram { get; private set; }

    /// <summary>Bản cũ đang chờ tín hiệu này; null khi chương trình do người dùng mở.</summary>
    internal Action? SignalOnline { get; set; }

    private void InitializeUpdates()
    {
        _loginPage.UsernameInput.TextChanged += (_, _) => _sinceLoginTyping.Restart();
        _loginPage.PasswordInput.TextChanged += (_, _) => _sinceLoginTyping.Restart();
        _view.Disposed += (_, _) => _updateFolder?.Dispose();
    }

    private void StartUpdates(IServerGateway source)
    {
        if (_mock is not null || _isClosing || !_machineVerified || _updateTask is not null ||
            !ReferenceEquals(_client, source))
        {
            return;
        }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_applicationLifetime.Token);
        _updateCancellation = cancellation;
        _updateTask = RunUpdatesAsync(source, cancellation.Token);
    }

    private async Task StopUpdatesAsync()
    {
        CancellationTokenSource? cancellation = _updateCancellation;
        Task? task = _updateTask;
        _updateCancellation = null;
        _updateTask = null;
        if (cancellation is null) return;

        cancellation.Cancel();
        if (task is not null) await task;
        cancellation.Dispose();
    }

    private async Task RunUpdatesAsync(IServerGateway source, CancellationToken cancellationToken)
    {
        try
        {
            if (SignalOnline is { } signal)
            {
                // Không chờ nhịp heartbeat đầu tiên sau 30 giây: bản cũ đang đợi.
                SessionResult<MachineHeartbeatAck> heartbeat =
                    await source.SendAsync<MachineHeartbeatRequest, SessionResult<MachineHeartbeatAck>>(
                        NetworkMessageTypes.MachineHeartbeat,
                        new MachineHeartbeatRequest(DateTimeOffset.UtcNow),
                        cancellationToken);
                if (!heartbeat.IsSuccess) return;
                SignalOnline = null;
                signal();
            }

            await Task.Delay(FirstUpdateCheck, cancellationToken);
            _updateFolder ??= UpdateFolder.ForThisProgram();
            PreparedUpdate update = await new UpdateAgent(
                source, _updateFolder, AppContext.BaseDirectory, IsIdleForUpdate)
                .WaitForUpdateAsync(cancellationToken);

            // Việc đổi bản sẽ dừng chính vòng lặp này nên phải chạy sau khi nó kết thúc.
            _view.BeginInvoke(new Action(() => _ = SwitchProgramAsync(source, update)));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or
                                       InvalidOperationException or TimeoutException or JsonException or
                                       InvalidDataException or CryptographicException)
        {
            // Mất kết nối hoặc đang đóng: lần xác thực máy sau sẽ bắt đầu lại.
        }
    }

    // Máy đang bị khóa từ xa cũng phải chờ: bản mới mở lên sẽ không khóa trong vài giây đầu.
    private bool IsIdleForUpdate() =>
        !_isClosing && !_busy && !IsSwitchingProgram && !_authenticated && !_closingSession && !_remoteLocked &&
        (_loginPage.Visible || _view.MaintenancePage.Visible) &&
        _loginPage.PasswordInput.TextLength == 0 &&
        (!_sinceLoginTyping.IsRunning || _sinceLoginTyping.Elapsed >= TypingPause) &&
        !Application.OpenForms.Cast<Form>().Any(form => form.Modal);

    private async Task SwitchProgramAsync(IServerGateway source, PreparedUpdate update)
    {
        if (!ReferenceEquals(_client, source)) return;
        await StopUpdatesAsync();
        if (!ReferenceEquals(_client, source)) return;
        if (!IsIdleForUpdate())
        {
            // Có người vừa ngồi vào máy.
            StartUpdates(source);
            return;
        }

        IsSwitchingProgram = true;
        _busy = true;
        _view.UpdatePage.ShowUpdate(update.Manifest.Version);
        ShowPage("updating");
        SetStatus($"Đang chuyển sang phiên bản {update.Manifest.Version}...");
        string? error;
        try
        {
            // Máy chỉ giữ một kết nối: nhường cho bản mới.
            await ResetConnectionAsync();
            error = await TryNewProgramAsync(update);
        }
        catch (OperationCanceledException)
        {
            // Windows đang tắt. Lần mở sau sẽ thấy việc cài còn dang dở và dùng bản cũ.
            return;
        }
        finally
        {
            _busy = false;
            IsSwitchingProgram = false;
        }

        if (error is null)
        {
            _view.Close();
            return;
        }

        ShowPage("machine");
        SetStatus(
            $"Đã quay lại phiên bản {_updateFolder!.Running}. {UpdateErrors.Describe(error)}",
            error: true);
        await StartReconnectAsync(failedClient: null, automatic: true);
    }

    /// <summary>Null khi bản mới đã nối được Server và từ nay là bản chính.</summary>
    private async Task<string?> TryNewProgramAsync(PreparedUpdate update)
    {
        UpdateFolder folder = _updateFolder!;
        string? error = UpdateErrors.NotStarted;
        try
        {
            folder.BeginTrial(update.Offer, update.Manifest);
            using StartedProgram? started =
                StartedProgram.TryStart(update.Program, StartedProgram.WhenOnline);
            if (started is not null)
            {
                error = await started.WaitAsync(
                    TimeSpan.FromSeconds(update.Manifest.ConfirmSeconds),
                    _applicationLifetime.Token);
                if (error is not null) started.Stop();
            }
        }
        catch (UpdateRejectedException ex)
        {
            error = ex.Code;
        }

        try
        {
            if (error is null) folder.Commit();
            else folder.RollBack(error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Bản mới đang chạy sẽ tự ghi lại; bản cũ thì vẫn nhớ kết quả để báo Server.
        }

        return error;
    }
}
