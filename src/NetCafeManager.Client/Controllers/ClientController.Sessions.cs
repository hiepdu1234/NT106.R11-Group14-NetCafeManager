using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Sessions;
using static NetCafeManager.Client.PageUi;
using NetCafeManager.Client.Pages;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{

    private bool _closingSession;

    private Task ProcessHeartbeatAcknowledgementAsync(
        IServerGateway source,
        MachineHeartbeatAck acknowledgement)
    {
        RecordHeartbeatAcknowledgement(source);

        return ProcessRemoteCommandAsync(
            source,
            acknowledgement.PendingCommand,
            acknowledgement.ComputerStatus,
            acknowledgement.MaintenanceReason);
    }

    private async Task ProcessRemoteCommandAsync(
        IServerGateway source,
        PendingRemoteCommand? command,
        string? computerStatus,
        string? maintenanceReason)
    {
        if (_isClosing ||
            !ReferenceEquals(_client, source))
        {
            return;
        }

        // Khi một lệnh còn đang chạy, trạng thái nhận được có thể là trạng thái trước lệnh.
        if (computerStatus is { } status && _remoteCommandsInProgress.Count == 0)
        {
            bool wasLocked = _remoteLocked;

            _remoteLocked =
                status == ComputerStatuses.Locked;

            if (wasLocked != _remoteLocked)
            {
                UpdateButtonStates();

                if (_remoteLocked)
                {
                    SetStatus(
                        "Máy đang bị khóa. Hãy liên hệ quản trị viên.",
                        error: true);
                }
                else
                {
                    SetStatus(
                        "Máy đã được quản trị viên mở khóa.",
                        success: true);
                }
            }

            await ApplyMaintenanceStatusAsync(source, status, maintenanceReason);
            if (_isClosing || !ReferenceEquals(_client, source))
            {
                return;
            }
        }

        if (command is null ||
            !_remoteCommandsInProgress.Add(command.CommandId))
        {
            return;
        }

        try
        {
            await ExecuteRemoteCommandAsync(
                source,
                command);
        }
        finally
        {
            _remoteCommandsInProgress.Remove(
                command.CommandId);
        }
    }


    private async Task<bool> SendRemoteCommandResultAsync(
        IServerGateway source,
        RemoteCommandResultRequest acknowledgement)
    {
        if (_isClosing ||
            !ReferenceEquals(_client, source) ||
            source.State != ConnectionState.Connected)
        {
            return false;
        }

        try
        {
            using var timeout =
                new CancellationTokenSource(
                    ClientTimeouts.UserAction);

            SessionResult<RemoteCommandSummary> result =
                await SendResultOnClientAsync<
                    SessionResult<RemoteCommandSummary>,
                    RemoteCommandResultRequest>(
                        source,
                        NetworkMessageTypes.MachineRemoteCommandResult,
                        acknowledgement,
                        timeout.Token);

            if (!result.IsSuccess ||
                result.Value is not { } summary ||
                summary.CommandId != acknowledgement.CommandId)
            {
                return false;
            }

            return summary.Status is
                RemoteCommandStatuses.Succeeded or
                RemoteCommandStatuses.Failed;
        }
        catch (Exception)
        {
            System.Diagnostics.Debug.WriteLine(
                "Remote command ACK not confirmed.");

            return false;
        }
    }

    // Kết thúc phiên và đăng xuất trên đúng kết nối đã cho.
    private async Task CloseSessionOnServerAsync(
        IServerGateway source,
        string reason,
        CancellationToken cancellationToken)
    {
        if (_activeSession is { } session)
        {
            SessionResult<UsageSessionSummary> ended =
                await SendResultOnClientAsync<
                    SessionResult<UsageSessionSummary>,
                    EndUsageSessionRequest>(
                        source,
                        NetworkMessageTypes.SessionEnd,
                        new EndUsageSessionRequest(session.SessionId, reason),
                        cancellationToken);
            EnsureSameConnection(source);
            if (!ended.IsSuccess && ended.ErrorCode != "SESSION_ALREADY_ENDED")
                throw new InvalidOperationException(ended.Message);
            _activeSession = null;
        }

        await SendOnClientAsync(source, NetworkMessageTypes.AuthLogout, new { }, cancellationToken);
        EnsureSameConnection(source);
        _authenticated = false;
    }

    // Trả về false khi phải kết nối lại để Server tự dọn phiên.
    private async Task<bool> CloseSessionOrReconnectAsync(IServerGateway source, string reason)
    {
        _closingSession = true;
        try
        {
            using var timeout = new CancellationTokenSource(ClientTimeouts.UserAction);
            await CloseSessionOnServerAsync(source, reason, timeout.Token);
            return true;
        }
        catch (Exception)
        {
            if (!_isClosing && ReferenceEquals(_client, source))
                _ = StartReconnectAsync(source, automatic: true);
            return false;
        }
        finally
        {
            _closingSession = false;
            UpdateButtonStates();
        }
    }

    private void EnsureSameConnection(IServerGateway source)
    {
        if (_isClosing || !ReferenceEquals(_client, source))
            throw new InvalidOperationException("Kết nối đã thay đổi.");
    }

    private void ClearSessionDisplay()
    {
        _clientPage.WelcomeLabel.Text = string.Empty;
        _clientPage.SessionLabel.Text = string.Empty;
        _adminPage.WelcomeLabel.Text = string.Empty;
        _adminPage.Dashboard.Clear();
        // Khách sau không nhận lại sản phẩm và số lượng khách trước đã chọn.
        _clientPage.ProductGrid.Rows.Clear();
        if (_pendingPurchaseCommandId == Guid.Empty)
        {
            _clientPage.PurchaseQuantity.Value = _clientPage.PurchaseQuantity.Minimum;
        }
        ResetBalanceWarning();
    }

    private async Task ExecuteRemoteCommandAsync(
        IServerGateway source,
        PendingRemoteCommand command)
    {
        if (_isClosing ||
            !ReferenceEquals(_client, source) ||
            command.CommandId == Guid.Empty)
        {
            return;
        }

        // Lệnh đã được xử lý: chỉ gửi lại kết quả.
        if (_remoteCommandResults.TryGetValue(
                command.CommandId,
                out var cachedResult))
        {
            // Heartbeat và poll có thể cùng mang một lệnh; đã xác nhận thì bỏ qua bản lặp.
            if (_confirmedRemoteCommands.Contains(command.CommandId)) return;
            await ConfirmRemoteCommandAsync(
                source,
                command.CommandType,
                cachedResult);

            return;
        }

        bool succeeded = false;
        string? errorCode = null;
        string? endReason = command.CommandType switch
        {
            RemoteCommandTypes.LockComputer => "KhoaTuXa",
            RemoteCommandTypes.LogoutComputer => "DangXuatTuXa",
            RemoteCommandTypes.ShutdownComputer => "TatMayTuXa",
            RemoteCommandTypes.RestartComputer => "KhoiDongLaiTuXa",
            _ => null
        };

        if (command.CommandType ==
                                        RemoteCommandTypes.UnlockComputer)
        {
            succeeded = true;
        }
        else if (endReason is null)
        {
            errorCode = "UNSUPPORTED";
        }
        else
        {
            _closingSession = true;
            try
            {
                if (_authenticated)
                {
                    using var timeout =
                        new CancellationTokenSource(
                            ClientTimeouts.UserAction);
                    await CloseSessionOnServerAsync(
                        source, endReason,
                        timeout.Token);
                }

                succeeded = true;
            }
            catch (Exception)
            {
                errorCode = "CLIENTERR";
            }
            finally
            {
                _closingSession = false;
            }
        }

        // Lưu kết quả trước khi gửi ACK (giới hạn kích thước cache để tránh rò rỉ bộ nhớ).
        var acknowledgement =
            new RemoteCommandResultRequest(
                command.CommandId,
                succeeded,
                errorCode);

        CacheRemoteCommandResult(command.CommandId, acknowledgement);

        // Chỉ cập nhật UI của đúng kết nối hiện tại.
        if (succeeded &&
            !_isClosing &&
            ReferenceEquals(_client, source))
        {
            if (command.CommandType == RemoteCommandTypes.LockComputer)
                _remoteLocked = true;
            else if (command.CommandType ==
                RemoteCommandTypes.UnlockComputer)
                _remoteLocked = false;

            if (!_authenticated)
            {
                ClearSessionDisplay();
                ShowPage("login");
            }
            UpdateButtonStates();

            SetStatus(
                "Đã xử lý lệnh tại máy trạm. " +
                "Đang xác nhận kết quả với Server.");
        }

        // Nếu ACK thất bại, giữ kết quả trong cache.
        // Khi nhận lại CommandId, chỉ gửi lại ACK.
        await ConfirmRemoteCommandAsync(
            source,
            command.CommandType,
            acknowledgement);
    }

    private async Task ConfirmRemoteCommandAsync(
        IServerGateway source,
        string commandType,
        RemoteCommandResultRequest acknowledgement)
    {
        bool confirmed =
            await SendRemoteCommandResultAsync(
                source,
                acknowledgement);

        // Lệnh này đã được xác nhận qua một bản lặp khác.
        if (confirmed && !_confirmedRemoteCommands.Add(acknowledgement.CommandId))
        {
            return;
        }

        if (!acknowledgement.Succeeded || _isClosing || !ReferenceEquals(_client, source))
        {
            return;
        }

        if (!confirmed)
        {
            SetStatus("Đã xử lý lệnh nhưng Server chưa xác nhận. Máy trạm sẽ gửi lại kết quả.", error: true);
            return;
        }

        switch (commandType)
        {
            case RemoteCommandTypes.LockComputer:
                SetStatus("Máy đã bị quản trị viên khóa.", error: true);
                break;
            case RemoteCommandTypes.UnlockComputer:
                SetStatus("Máy đã được quản trị viên mở khóa.", success: true);
                break;
            case RemoteCommandTypes.LogoutComputer:
                SetStatus("Quản trị viên đã kết thúc phiên và đăng xuất máy này.");
                break;
            case RemoteCommandTypes.ShutdownComputer:
            case RemoteCommandTypes.RestartComputer:
                // Chỉ tắt sau khi Server đã lưu kết quả, để lệnh không bị giao lại khi máy bật lên.
                RunPowerCommand(restart: commandType == RemoteCommandTypes.RestartComputer);
                break;
        }
    }

    private void RunPowerCommand(bool restart)
    {
        string action = restart ? "Khởi động lại" : "Tắt máy";
        if (Environment.GetEnvironmentVariable("NETCAFE_ALLOW_REAL_OS_POWER") != "1")
        {
            SetStatus(
                $"Đã nhận lệnh {action} từ quản trị viên " +
                $"(chế độ an toàn Demo: không {action.ToLowerInvariant()} Windows thật).");
            return;
        }

        try
        {
            using var process = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(
                    Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                    restart ? "/r /t 5" : "/s /t 5")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            SetStatus($"Máy sẽ thực hiện lệnh {action} sau 5 giây.", error: true);
        }
        catch (Exception)
        {
            SetStatus($"Không thực hiện được lệnh {action} trên Windows.", error: true);
        }
    }

    internal async Task EndSessionAsync()
    {
        if (!_authenticated) return;
        EnsureMachineVerified();
        using var timeout = new CancellationTokenSource(ClientTimeouts.UserAction);
        if (_activeSession is not null)
        {
            SessionResult<UsageSessionSummary> ended =
                await SendResultAsync<SessionResult<UsageSessionSummary>>(
                    NetworkMessageTypes.SessionEnd,
                    new EndUsageSessionRequest(_activeSession.SessionId, "DangXuat"),
                    timeout.Token);
            if (!ended.IsSuccess)
                throw new InvalidOperationException(ended.Message);
            _activeSession = null;
        }

        // Stop queued Admin work and discard old UI responses before logout.
        if (_adminPage.Dashboard.HasActiveSession)
        {
            IServerGateway source = _client!;
            _adminPage.Dashboard.Clear();
            try
            {
                await _adminSendGate.WaitAsync(timeout.Token);
                _adminSendGate.Release();
                if (!ReferenceEquals(_client, source) || !CanOpenLogin)
                    throw new InvalidOperationException("Kết nối đã thay đổi trong lúc đăng xuất.");
                await SendOnClientAsync(source, NetworkMessageTypes.AuthLogout, new { }, timeout.Token);
                if (!ReferenceEquals(_client, source)) return;
            }
            catch
            {
                if (ReferenceEquals(_client, source) && await ResetConnectionAsync(source) && !_isClosing)
                    ShowPage("machine");
                throw;
            }
        }
        else
        {
            await SendAsync(NetworkMessageTypes.AuthLogout, new { }, timeout.Token);
        }
        _authenticated = false;
        ClearSessionDisplay();
        ShowPage("login");
        UpdateButtonStates();
        SetStatus("Đã kết thúc phiên và đăng xuất.", success: true);
    }

    internal async Task LoadProductsAsync(CancellationToken cancellationToken = default)
    {
        EnsureMachineVerified();
        List<ServiceItemSummary> products = await SendResultAsync<List<ServiceItemSummary>>(
            NetworkMessageTypes.ProductList, new { }, cancellationToken);
        DataGridView grid = _clientPage.ProductGrid;
        bool firstLoad = grid.Rows.Count == 0;
        int? selectedId = SelectedProductId();
        grid.Rows.Clear();
        foreach (ServiceItemSummary product in products)
        {
            grid.Rows.Add(product.Id, product.Name,
                $"{product.UnitPrice:N0} đ", product.StockQuantity ?? 0);
        }

        // Giữ đúng sản phẩm khách đang chọn. Nếu nó không còn thì bỏ chọn,
        // không tự nhảy sang sản phẩm khác để tránh mua nhầm.
        DataGridViewRow? selected = firstLoad
            ? grid.Rows.Cast<DataGridViewRow>().FirstOrDefault()
            : grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(row =>
                selectedId is not null && row.Cells["Id"].Value is int id && id == selectedId);
        grid.CurrentCell = selected?.Cells["Id"];
        grid.ClearSelection();
        if (selected is not null)
        {
            selected.Selected = true;
        }
        SetStatus($"Đã tải {products.Count} sản phẩm.", success: true);
    }

    // Chỉ mua dòng đang được tô chọn trên màn hình.
    private int? SelectedProductId() =>
        _clientPage.ProductGrid.SelectedRows.Count == 1 &&
        _clientPage.ProductGrid.SelectedRows[0].Cells["Id"].Value is int id
            ? id
            : null;

    private readonly SemaphoreSlim _adminSendGate = new(1, 1);

    internal async Task<JsonElement> SendAdminAsync(
        string type,
        object payload,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SendAdminOnceAsync(type, payload, cancellationToken);
        }
        catch (StepUpRequiredException required)
        {
            // Server đã từ chối trước khi làm gì, nên gửi lại sau khi xác thực là an toàn.
            await StepUpAsync(required, cancellationToken);
            return await SendAdminOnceAsync(type, payload, cancellationToken);
        }
    }

    private async Task<JsonElement> SendAdminOnceAsync(
        string type,
        object payload,
        CancellationToken cancellationToken)
    {
        // Cancellation prevents queued UI requests and discards obsolete replies.
        // Once a frame is in flight, allow it to finish (the agent has its own limit).
        // Interrupting a read without closing the socket can corrupt the next frame.
        if (!await _adminSendGate.WaitAsync(ClientTimeouts.Queue, cancellationToken))
            throw new TimeoutException("Quá thời gian chờ gửi yêu cầu Admin.");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureMachineVerified();
            if (!_authenticated || !_adminPage.Dashboard.HasActiveSession || _isClosing || _remoteLocked)
                throw new InvalidOperationException("Phiên quản trị không còn hiệu lực.");
            IServerGateway source = _client!;
            JsonElement response;
            try
            {
                response = await SendOnClientAsync(source, type, payload, CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or
                InvalidDataException or JsonException or OperationCanceledException or ObjectDisposedException)
            {
                if (ReferenceEquals(_client, source) && !_isClosing)
                    _ = StartReconnectAsync(source, automatic: true);
                throw;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_client, source) || !_authenticated || _isClosing)
                throw new OperationCanceledException("Phiên quản trị đã thay đổi.");
            return response.Clone();
        }
        finally
        {
            _adminSendGate.Release();
        }
    }

    internal async Task PurchaseProductAsync()
    {
        EnsureMachineVerified();
        if (!_authenticated || _activeSession is null)
            throw new InvalidOperationException("Không có phiên sử dụng đang hoạt động.");
        if (SelectedProductId() is not { } productId)
            throw new InvalidOperationException("Hãy chọn sản phẩm cần mua.");

        int quantity = (int)_clientPage.PurchaseQuantity.Value;
        Guid commandId = GetOrCreatePurchaseCommandId(productId, quantity);
        InventoryResult<ProductPurchaseReceipt> purchase;
        try
        {
            purchase = await SendResultAsync<InventoryResult<ProductPurchaseReceipt>>(
                NetworkMessageTypes.ProductPurchase,
                new PurchaseProductRequest(productId, quantity, commandId),
                CancellationToken.None);
        }
        catch
        {
            // Giữ CommandId khi mất response. Sau khi reconnect, người dùng bấm
            // mua lại đúng sản phẩm/số lượng sẽ nhận kết quả cũ thay vì bị trừ lần hai.
            throw;
        }

        if (!purchase.IsSuccess || purchase.Value is null)
        {
            ClearPendingPurchaseCommand();
            throw new InvalidOperationException(purchase.Message);
        }

        ClearPendingPurchaseCommand();
        _clientPage.PurchaseQuantity.Value = _clientPage.PurchaseQuantity.Minimum;
        ProductPurchaseReceipt receipt = purchase.Value;
        _clientPage.WelcomeLabel.Text = $"Số dư còn lại: {receipt.RemainingBalance:N0} đồng.";
        await LoadProductsAsync();
        MessageBox.Show(_view,
            $"Mua hàng thành công!\nSản phẩm: {receipt.ProductName}\n" +
            $"Số lượng: {receipt.Quantity}\nĐơn giá: {receipt.UnitPrice:N0} đ\n" +
            $"Thành tiền: {receipt.TotalAmount:N0} đ\n" +
            $"Số dư còn lại: {receipt.RemainingBalance:N0} đ",
            "Thanh toán thành công", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private Guid GetOrCreatePurchaseCommandId(int productId, int quantity)
    {
        if (_pendingPurchaseCommandId == Guid.Empty ||
            _pendingPurchaseProductId != productId ||
            _pendingPurchaseQuantity != quantity)
        {
            _pendingPurchaseCommandId = Guid.NewGuid();
            _pendingPurchaseProductId = productId;
            _pendingPurchaseQuantity = quantity;
        }

        return _pendingPurchaseCommandId;
    }

    private void ClearPendingPurchaseCommand()
    {
        _pendingPurchaseCommandId = Guid.Empty;
        _pendingPurchaseProductId = 0;
        _pendingPurchaseQuantity = 0;
    }
}
