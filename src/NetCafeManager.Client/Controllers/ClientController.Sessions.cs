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

    private Task ProcessHeartbeatAcknowledgementAsync(
        IServerGateway source,
        MachineHeartbeatAck acknowledgement)
    {
        RecordHeartbeatAcknowledgement(source);

        return ProcessRemoteCommandAsync(
            source,
            acknowledgement.PendingCommand,
            acknowledgement.ComputerStatus);
    }

    private async Task ProcessRemoteCommandAsync(
        IServerGateway source,
        PendingRemoteCommand? command,
        string? computerStatus)
    {
        if (_isClosing ||
            !ReferenceEquals(_client, source))
        {
            return;
        }

        if (computerStatus is { } status)
        {
            bool wasLocked = _remoteLocked;

            _remoteLocked =
                status == ComputerStatuses.Locked;

            if (wasLocked != _remoteLocked)
            {
                UpdateButtonStates();

                if (!_remoteLocked)
                {
                    SetStatus(
                        "Máy đã được quản trị viên mở khóa.",
                        success: true);
                }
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
                    TimeSpan.FromSeconds(10));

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
            await SendRemoteCommandResultAsync(
                source,
                cachedResult);

            return;
        }

        bool succeeded = false;
        string? errorCode = null;

        try
        {
            if (command.CommandType is not
                    RemoteCommandTypes.LockComputer
                and not RemoteCommandTypes.LogoutComputer)
            {
                errorCode = "UNSUPPORTED";
            }
            else
            {
                using var timeout =
                    new CancellationTokenSource(
                        TimeSpan.FromSeconds(20));

                if (_authenticated &&
                    _activeSession is not null)
                {
                    SessionResult<UsageSessionSummary> ended =
                        await SendResultOnClientAsync<
                            SessionResult<UsageSessionSummary>,
                            EndUsageSessionRequest>(
                                source,
                                NetworkMessageTypes.SessionEnd,
                                new EndUsageSessionRequest(
                                    _activeSession.SessionId,
                                    command.CommandType ==
                                        RemoteCommandTypes.LockComputer
                                        ? "KhoaTuXa"
                                        : "DangXuatTuXa"),
                                timeout.Token);

                    if (_isClosing ||
                        !ReferenceEquals(_client, source))
                    {
                        throw new InvalidOperationException(
                            "Kết nối đã thay đổi.");
                    }

                    if (!ended.IsSuccess)
                    {
                        throw new InvalidOperationException(
                            ended.Message);
                    }

                    _activeSession = null;
                }

                if (_authenticated)
                {
                    await SendOnClientAsync(
                        source,
                        NetworkMessageTypes.AuthLogout,
                        new { },
                        timeout.Token);

                    if (_isClosing ||
                        !ReferenceEquals(_client, source))
                    {
                        throw new InvalidOperationException(
                            "Kết nối đã thay đổi.");
                    }

                    _authenticated = false;
                }

                succeeded = true;
            }
        }
        catch (Exception)
        {
            errorCode = "CLIENTERR";
        }

        // Lưu kết quả trước khi gửi ACK.
        var acknowledgement =
            new RemoteCommandResultRequest(
                command.CommandId,
                succeeded,
                errorCode);

        _remoteCommandResults[command.CommandId] =
            acknowledgement;

        // Chỉ cập nhật UI của đúng kết nối hiện tại.
        if (succeeded &&
            !_isClosing &&
            ReferenceEquals(_client, source))
        {
            _clientPage.WelcomeLabel.Text = string.Empty;
            _clientPage.SessionLabel.Text = string.Empty;
            _adminPage.WelcomeLabel.Text = string.Empty;
            _adminPage.Dashboard.Clear();

            if (command.CommandType ==
                RemoteCommandTypes.LockComputer)
            {
                _remoteLocked = true;
            }

            ShowPage("login");
            UpdateButtonStates();

            SetStatus(
                "Đã xử lý lệnh tại Client. " +
                "Đang xác nhận kết quả với Server.");
        }

        // Nếu ACK thất bại, giữ kết quả trong cache.
        // Khi nhận lại CommandId, chỉ gửi lại ACK.
        bool confirmed =
            await SendRemoteCommandResultAsync(
                source,
                acknowledgement);

        if (!confirmed)
        {
            System.Diagnostics.Debug.WriteLine(
                "Remote command result retained for retry.");
        }
    }


    private void HandleBalanceStatusChanged(
        IServerGateway source,
        SessionBalanceStatus status)
    {
        if (_isClosing || !ReferenceEquals(_client, source) || !_view.IsHandleCreated)
        {
            return;
        }

        _view.BeginInvoke(new Action(async () =>
        {
            if (_isClosing || !ReferenceEquals(_client, source)) return;

            if (status.SessionEnded)
            {
                _activeSession = null;
                _clientPage.WelcomeLabel.Text = "Số dư còn lại: 0 đồng.";
                _clientPage.SessionLabel.Text = status.Message;
                SetStatus(status.Message, error: true);
                MessageBox.Show(
                    _view,
                    status.Message,
                    "Phiên đã tự động kết thúc",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await SendAsync(NetworkMessageTypes.AuthLogout, new { }, timeout.Token);
                }
                catch
                {
                    await ResetConnectionAsync(source);
                }
                _authenticated = false;
                _balanceWarningShown = false;
                ShowPage("login");
                return;
            }

            if (!status.HasActiveSession) return;
            _clientPage.WelcomeLabel.Text = $"Số dư khả dụng ước tính: {status.RemainingBalance:N0} đồng.";
            if (status.ShouldWarn)
            {
                _clientPage.SessionLabel.Text =
                    $"Còn khoảng {Math.Max(0, Math.Ceiling(status.EstimatedRemaining.TotalMinutes))} phút sử dụng.";
                SetStatus(status.Message, error: true);
                if (!_balanceWarningShown)
                {
                    _balanceWarningShown = true;
                    MessageBox.Show(
                        _view,
                        status.Message,
                        "Cảnh báo số dư",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
        }));
    }

    internal async Task EndSessionAsync()
    {
        if (!_authenticated) return;
        EnsureMachineVerified();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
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
        _clientPage.WelcomeLabel.Text = string.Empty;
        _clientPage.SessionLabel.Text = string.Empty;
        _adminPage.WelcomeLabel.Text = string.Empty;
        _adminPage.Dashboard.Clear();
        ShowPage("login");
        UpdateButtonStates();
        SetStatus("Đã kết thúc phiên và đăng xuất.", success: true);
    }

    internal async Task LoadProductsAsync(CancellationToken cancellationToken = default)
    {
        EnsureMachineVerified();
        List<ServiceItemSummary> products = await SendResultAsync<List<ServiceItemSummary>>(
            NetworkMessageTypes.ProductList, new { }, cancellationToken);
        _clientPage.ProductGrid.Rows.Clear();
        foreach (ServiceItemSummary product in products)
        {
            _clientPage.ProductGrid.Rows.Add(product.Id, product.Name,
                $"{product.UnitPrice:N0} đ", product.StockQuantity ?? 0);
        }
        if (_clientPage.ProductGrid.Rows.Count > 0)
            _clientPage.ProductGrid.Rows[0].Selected = true;
        SetStatus($"Đã tải {products.Count} sản phẩm.", success: true);
    }

    private readonly SemaphoreSlim _adminSendGate = new(1, 1);

    internal async Task<JsonElement> SendAdminAsync(
        string type,
        object payload,
        CancellationToken cancellationToken)
    {
        // Cancellation prevents queued UI requests and discards obsolete replies.
        // Once a frame is in flight, allow it to finish (agent has its own 10s timeout).
        // Interrupting a read without closing the socket can corrupt the next frame.
        if (!await _adminSendGate.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken))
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
        if (_clientPage.ProductGrid.CurrentRow is null ||
            !int.TryParse(Convert.ToString(_clientPage.ProductGrid.CurrentRow.Cells["Id"].Value), out int productId))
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
