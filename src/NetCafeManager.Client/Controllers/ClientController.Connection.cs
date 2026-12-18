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
    internal async Task InitializeStartupAsync()
    {
        if (_isClosing) return;

        if (string.IsNullOrWhiteSpace(_machinePage.ServerHostInput.Text) ||
            !int.TryParse(_machinePage.ServerPortInput.Text.Trim(), out int port) ||
            port is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(_machinePage.MachineNameInput.Text) ||
            string.IsNullOrWhiteSpace(_machinePage.MachineKeyInput.Text))
        {
            ShowPage("machine");
            SetStatus("Chưa có cấu hình ghép nối đầy đủ. Hãy thiết lập và xác thực thiết bị.");
            return;
        }

        // Tái sử dụng handshake thật; không đánh dấu máy đã xác thực chỉ vì có cấu hình.
        await ExecuteAsync(HandshakeAsync);
    }

    private async Task InvalidateConnectionSettingsAsync()
    {
        if (_client is null && !_machineVerified && !_authenticated)
        {
            if (!_busy && _connectionState == ConnectionState.Disconnected)
                DisplayConnection(ConnectionDisplayState.NotConnected);
            return;
        }

        await ExecuteAsync(async () =>
        {
            await ResetConnectionAsync();
            ShowPage("machine");
            SetStatus("Cấu hình thiết bị đã thay đổi. Hãy xác thực thiết bị lại.");
        });
    }

    private void SetConnectionState(ConnectionState state)
    {
        if (_view.IsDisposed || _view.Disposing)
        {
            return;
        }

        var previous = _connectionState;
        _connectionState = state;
        DisplayConnection(state switch
        {
            ConnectionState.Connecting => ConnectionDisplayState.Connecting,
            ConnectionState.Connected => _machineVerified ? ConnectionDisplayState.MachineVerified : ConnectionDisplayState.Connected,
            ConnectionState.Reconnecting => ConnectionDisplayState.Reconnecting,
            _ => previous is ConnectionState.Connected or ConnectionState.Reconnecting
                ? ConnectionDisplayState.Lost : ConnectionDisplayState.NotConnected
        });
        UpdateButtonStates();
    }

    private void DisplayConnection(ConnectionDisplayState state)
    {
        if (!_view.IsDisposed && !_view.Disposing)
            _view.RenderConnectionState(state);
    }

    private static ConnectionDisplayState DescribeConnectionFailure(Exception? error) => error switch
    {
        ServerCertificateRejectedException => ConnectionDisplayState.InvalidCertificate,
        System.Security.Authentication.AuthenticationException => ConnectionDisplayState.TlsFailed,
        MachineHandshakeRejectedException => ConnectionDisplayState.Rejected,
        System.Net.Sockets.SocketException ex when ex.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused
            => ConnectionDisplayState.Rejected,
        _ => ConnectionDisplayState.ConnectionFailed
    };

    // A new instance for each transport lifecycle; never reuse a disposed gateway.
    private IServerGateway CreateGateway()
    {
        IServerGateway client = _gatewayFactory();
        client.StateChanged += HandleGatewayStateChanged;
        client.HeartbeatFailed += HandleHeartbeatFailure;
        client.BalanceStatusChanged += HandleBalanceStatusChanged;
        client.HeartbeatReceived += HandleHeartbeatReceived;
        return client;
    }

    private async Task ReleaseGatewayAsync(IServerGateway client)
    {
        client.StateChanged -= HandleGatewayStateChanged;
        client.HeartbeatFailed -= HandleHeartbeatFailure;
        client.BalanceStatusChanged -= HandleBalanceStatusChanged;
        client.HeartbeatReceived -= HandleHeartbeatReceived;
        await client.DisconnectAsync();
    }

    private ServerConnectionOptions ReadConnectionOptions(string host) => new(
        host, ReadServerPort(), _machinePage.MachineNameInput.Text.Trim(),
        _machinePage.UseTlsInput.Checked, _machinePage.ServerCertificateInput.Text);

    private void HandleGatewayStateChanged(object? sender, ConnectionStateChangedEventArgs args)
    {
        if (sender is not IServerGateway source || _isClosing ||
            _view.IsDisposed || !_view.IsHandleCreated) return;

        // Gateway state is transport state, not machine authentication state.
        // Existing controller handshake/reconnect paths own navigation and recovery.
        void Apply()
        {
            if (_isClosing || _view.IsDisposed || !ReferenceEquals(_client, source) ||
                source.State != args.State) return;
            if (args.State == ConnectionState.Disconnected && _machineVerified &&
                _connectionState == ConnectionState.Connected)
            {
                DisplayConnection(ConnectionDisplayState.Lost);
                UpdateButtonStates();
            }
        }
        try
        {
            if (_view.InvokeRequired) _view.BeginInvoke((Action)Apply);
            else Apply();
        }
        catch (InvalidOperationException) { /* Form is closing. */ }
    }

    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_client is not null)
        {
            if (_client.State != ConnectionState.Connected)
                throw new IOException("Gateway chưa kết nối hoặc đã mất kết nối.");
            return;
        }

        string host = _machinePage.ServerHostInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new InvalidOperationException("Vui lòng nhập địa chỉ Server.");
        }

        IServerGateway client = CreateGateway();
        _client = client;
        DisplayConnection(ConnectionDisplayState.Connecting);
        try
        {
            await client.ConnectAsync(ReadConnectionOptions(host), cancellationToken);
            if (ReferenceEquals(_client, client)) DisplayConnection(ConnectionDisplayState.Connected);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_client, client))
            {
                _client = null;
                DisplayConnection(DescribeConnectionFailure(ex));
            }
            await ReleaseGatewayAsync(client);
            throw;
        }
    }

    private async Task<IServerGateway> GetGatewayForRequestAsync(
        string type, CancellationToken cancellationToken)
    {
        bool isPasswordRecovery = type is
            NetworkMessageTypes.AuthForgotPassword or
            NetworkMessageTypes.AuthVerifyOtp or
            NetworkMessageTypes.AuthResetPassword;

        if (!isPasswordRecovery &&
            (_connectionState != ConnectionState.Connected || !_machineVerified || _client is null))
            throw new InvalidOperationException(
                "Client chưa xác thực kết nối với Server. Hãy kết nối lại và xác thực máy.");

        await EnsureConnectedAsync(cancellationToken);
        SetStatus("Đang gửi yêu cầu tới Server...");
        return _client ?? throw new IOException("Kết nối đã bị đóng.");
    }

    private async Task<JsonElement> SendAsync<T>(
        string type, T payload, CancellationToken cancellationToken)
    {
        IServerGateway client = await GetGatewayForRequestAsync(type, cancellationToken);
        return await SendOnClientAsync(client, type, payload, cancellationToken);
    }

    private Task<JsonElement> SendOnClientAsync<T>(
        IServerGateway client, string type, T payload, CancellationToken cancellationToken) =>
        client.SendAsync<T, JsonElement>(type, payload, cancellationToken);

    private Task<TResponse> SendResultOnClientAsync<TResponse, TPayload>(
        IServerGateway client, string type, TPayload payload, CancellationToken cancellationToken)
        where TResponse : class =>
        client.SendAsync<TPayload, TResponse>(type, payload, cancellationToken);

    private async Task<T> SendResultAsync<T>(
        string type, object payload, CancellationToken cancellationToken) where T : class
    {
        IServerGateway client = await GetGatewayForRequestAsync(type, cancellationToken);
        return await client.SendAsync<object, T>(type, payload, cancellationToken);
    }

    private void HandleHeartbeatReceived(
        IServerGateway source,
        MachineHeartbeatAck acknowledgement)
    {
        if (_isClosing || !ReferenceEquals(_client, source) || !_view.IsHandleCreated)
        {
            return;
        }

        try
        {
            _view.BeginInvoke(new Action(() =>
                _ = ProcessHeartbeatAcknowledgementAsync(source, acknowledgement)));
        }
        catch (InvalidOperationException)
        {
            // Form may be closing while the heartbeat callback is queued.
        }
    }

    private void HandleHeartbeatFailure(
        IServerGateway failedClient,
        Exception exception)
    {
        if (_view.IsDisposed || _view.Disposing || _isClosing ||
            _applicationLifetime.IsCancellationRequested || !_view.IsHandleCreated)
        {
            return;
        }

        try
        {
            _view.BeginInvoke(new Action(() =>
            {
                if (_isClosing || !ReferenceEquals(_client, failedClient))
                {
                    return;
                }

                SetConnectionState(ConnectionState.Disconnected);
                SetStatus("Heartbeat thất bại. Client đã khóa giao dịch và đang khôi phục kết nối.",
                    error: true);

                if (Volatile.Read(ref _reconnectInProgress) == 1)
                {
                    Interlocked.Exchange(ref _reconnectRequested, 1);
                    return;
                }

                _ = StartReconnectAsync(failedClient, automatic: true);
            }));
        }
        catch (InvalidOperationException)
        {
            // Form có thể đang đóng khi callback heartbeat được đưa về UI thread.
        }
    }

    private async Task HandleNetworkFailureAsync()
    {
        if (_connectionState == ConnectionState.Disconnected && _client is not null && !_machineVerified && !_isClosing)
        {
            await ResetConnectionAsync(_client);
            DisplayConnection(ConnectionDisplayState.Lost);
            return;
        }

        if (_connectionState is ConnectionState.Reconnecting or
            ConnectionState.Disconnected)
        {
            // Một callback từ request cũ không được phép hủy socket mới đang handshake.
            return;
        }

        if (_connectionState == ConnectionState.Connected && _machineVerified)
        {
            await StartReconnectAsync(_client, automatic: true);
            return;
        }

        await ResetConnectionAsync();
        SetConnectionState(ConnectionState.Disconnected);
    }



    internal Task StartReconnectAsync(
        IServerGateway? failedClient,
        bool automatic)
    {
        if (_isClosing ||
            _applicationLifetime.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        if (failedClient is not null &&
            !ReferenceEquals(_client, failedClient))
        {
            return Task.CompletedTask;
        }

        if (Interlocked.CompareExchange(
                ref _reconnectInProgress, 1, 0) != 0)
        {
            return _reconnectTask ?? Task.CompletedTask;
        }

        _reconnectTask = ReconnectCoreAsync(
            failedClient,
            automatic);

        return _reconnectTask;
    }



    private async Task ReconnectCoreAsync(
        IServerGateway? failedClient,
        bool automatic)
    {
        try
        {
            SetConnectionState(ConnectionState.Reconnecting);
            bool reset = await ResetConnectionAsync(
                failedClient,
                updateConnectionState: false);
            if (!reset || _isClosing)
            {
                return;
            }

            ShowPage("machine");
            SetConnectionState(ConnectionState.Reconnecting);

            TimeSpan[] retryDelays = automatic
                ? [
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromSeconds(2),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(10),
                    TimeSpan.FromSeconds(30)
                ]
                : [
                    TimeSpan.Zero,
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromSeconds(2),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(10),
                    TimeSpan.FromSeconds(30)
                ];

            Exception? lastError = null;
            for (int attempt = 0; attempt < retryDelays.Length; attempt++)
            {
                CancellationToken cancellationToken = _applicationLifetime.Token;
                if (retryDelays[attempt] > TimeSpan.Zero)
                {
                    await Task.Delay(retryDelays[attempt], cancellationToken);
                }

                if (_isClosing)
                {
                    return;
                }

                SetConnectionState(ConnectionState.Reconnecting);
                SetStatus(
                    $"Đang kết nối lại với Server... lần thử " +
                    $"{attempt + 1}/{retryDelays.Length}");

                using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);
                attemptTimeout.CancelAfter(TimeSpan.FromSeconds(20));

                try
                {
                    VerifiedMachine verified = await ConnectAndHandshakeAsync(
                        attemptTimeout.Token);
                    if (_isClosing)
                    {
                        await ResetConnectionAsync(_client);
                        return;
                    }

                    SetConnectionState(ConnectionState.Connected);
                    ShowPage("login");
                    if (_client is { } connectedGateway)
                    {
                        StartCommandPolling(connectedGateway);
                    }
                    SetStatus(
                        $"Đã kết nối lại và xác thực máy {verified.MachineName}. " +
                        "Vui lòng đăng nhập lại để tạo phiên mới.",
                        success: true);
                    return;
                }
                catch (OperationCanceledException)
                    when (_applicationLifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    lastError = exception;
                    await ResetConnectionAsync();
                    if (!_isClosing)
                    {
                        SetConnectionState(ConnectionState.Reconnecting);
                    }
                }
            }

            SetConnectionState(ConnectionState.Disconnected);
            DisplayConnection(DescribeConnectionFailure(lastError));
            SetStatus(
                $"Không thể kết nối lại sau {retryDelays.Length} lần thử. " +
                "Kiểm tra cấu hình, Server và mạng rồi thử lại.",
                error: true);
        }
        catch (OperationCanceledException)
            when (_applicationLifetime.IsCancellationRequested)
        {
            // Đóng ứng dụng đã hủy chu kỳ reconnect.
        }
        finally
        {
            Interlocked.Exchange(ref _reconnectInProgress, 0);
            _reconnectTask = null;
            if (!_isClosing && !_view.IsDisposed && _view.IsHandleCreated)
            {
                UpdateButtonStates();
                if (Interlocked.Exchange(ref _reconnectRequested, 0) == 1)
                {
                    _ = StartReconnectAsync(_client, automatic: true);
                }
            }
        }
    }


    private async Task<bool> ResetConnectionAsync(
        IServerGateway? expectedClient = null,
        bool updateConnectionState = true)
    {
        IServerGateway? current = _client;

        if (expectedClient is not null &&
            !ReferenceEquals(current, expectedClient))
        {
            return false;
        }

        StopHeartbeatDisplay();

        _client = null;

        if (_registrationActive)
        {
            ResetRegistration();
        }
        // Vô hiệu hóa phiên xác thực cũ.
        _activeSession = null;
        _machineVerified = false;
        _authenticated = false;
        _balanceWarningShown = false;

        // Xóa dữ liệu hiển thị của phiên cũ.
        _adminPage.Dashboard.Clear();

        _loginPage.PasswordInput.Clear();
        _clientPage.WelcomeLabel.Text = string.Empty;
        _clientPage.SessionLabel.Text = string.Empty;
        _adminPage.WelcomeLabel.Text = string.Empty;

        _machinePage.MachineStatusLabel.Text =
            "Máy chưa được xác thực.";

        if (updateConnectionState)
        {
            SetConnectionState(ConnectionState.Disconnected);
        }
        else
        {
            UpdateButtonStates();
        }

        // Dừng Polling trước khi giải phóng Gateway.
        await StopCommandPollingAsync();

        // Giải phóng Gateway sau khi vô hiệu hóa phiên cũ.
        if (current is not null)
        {
            await ReleaseGatewayAsync(current);
        }

        return true;
    }


    private void EnsureMachineVerified()
    {
        if (_client is null ||
            !_machineVerified ||
            _connectionState != ConnectionState.Connected)
        {
            throw new InvalidOperationException(
                "Hãy kết nối và xác thực máy trạm với Server trước khi đăng nhập.");
        }
        if (_client.State != ConnectionState.Connected)
            throw new IOException("Gateway đã mất kết nối.");
    }

    private async Task<VerifiedMachine> ConnectAndHandshakeAsync(
        CancellationToken cancellationToken)
    {
        string host = _machinePage.ServerHostInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new InvalidOperationException("Vui lòng nhập địa chỉ Server.");
        }
        if (string.IsNullOrWhiteSpace(_machinePage.MachineNameInput.Text))
        {
            throw new InvalidOperationException("Vui lòng nhập tên máy.");
        }

        byte[] machineKey;
        try
        {
            machineKey = Convert.FromBase64String(_machinePage.MachineKeyInput.Text.Trim());
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("Khóa máy Base64 không hợp lệ.");
        }

        if (machineKey.Length < 32)
        {
            CryptographicOperations.ZeroMemory(machineKey);
            throw new InvalidOperationException("Khóa máy phải chứa ít nhất 32 byte.");
        }

        IServerGateway client;
        try { client = CreateGateway(); }
        catch { CryptographicOperations.ZeroMemory(machineKey); throw; }
        _client = client;

        try
        {
            await client.ConnectAsync(ReadConnectionOptions(host), cancellationToken);

            DisplayConnection(ConnectionDisplayState.AuthenticatingMachine);
            SessionResult<MachineHandshakeChallenge> challenge =
                await SendResultOnClientAsync<
                    SessionResult<MachineHandshakeChallenge>,
                    MachineHandshakeBeginRequest>(
                    client,
                    NetworkMessageTypes.MachineHandshakeBegin,
                    new MachineHandshakeBeginRequest(_machinePage.MachineNameInput.Text.Trim()),
                    cancellationToken);
            if (!challenge.IsSuccess || challenge.Value is null)
            {
                throw new MachineHandshakeRejectedException();
            }

            string proof = MachineHandshakeProof.ComputeBase64(machineKey, challenge.Value);
            SessionResult<VerifiedMachine> completed =
                await SendResultOnClientAsync<
                    SessionResult<VerifiedMachine>,
                    MachineHandshakeCompleteRequest>(
                    client,
                    NetworkMessageTypes.MachineHandshakeComplete,
                    new MachineHandshakeCompleteRequest(challenge.Value.ChallengeId, proof),
                    cancellationToken);
            if (!completed.IsSuccess || completed.Value is null)
            {
                throw new MachineHandshakeRejectedException();
            }

            _machineVerified = true;
            _authenticated = false;
            _activeSession = null;
            client.StartHeartbeat(completed.Value.MachineName);
            _machinePage.MachineStatusLabel.Text = $"Đã xác thực: {completed.Value.MachineName}";
            if (_mock is null)
            {
                _settings = DesktopSettings.Create(
                    _machinePage.ServerHostInput.Text,
                    ReadServerPort(),
                    SelectedMode(),
                    completed.Value.MachineName,
                    _machinePage.MachineKeyInput.Text,
                    _machinePage.UseTlsInput.Checked,
                    _machinePage.ServerCertificateInput.Text);
                _settings.Save();
            }
            UpdateDeviceBadge();

            StartHeartbeatDisplay();

            return completed.Value;
        }
        catch
        {
            if (ReferenceEquals(_client, client))
            {
                _client = null;
            }
            await ReleaseGatewayAsync(client);
            _machineVerified = false;
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(machineKey);
        }
    }

    private WorkstationMode SelectedMode() =>
        _machinePage.DeviceModeInput.SelectedItem is WorkstationMode mode
            ? mode
            : WorkstationMode.Client;

    private int ReadServerPort()
    {
        if (!int.TryParse(_machinePage.ServerPortInput.Text.Trim(), out int port) ||
            port is < 1 or > 65535)
        {
            throw new InvalidOperationException(
                "Cổng Server phải là số trong khoảng 1-65535.");
        }

        return port;
    }

    internal async Task HandshakeAsync()
    {
        if (!Require(_machinePage.ServerHostInput, "Vui lòng nhập địa chỉ Server.")) return;
        _ = ReadServerPort();
        if (!Require(_machinePage.MachineNameInput, "Vui lòng nhập tên máy.")) return;
        if (!Require(_machinePage.MachineKeyInput, "Vui lòng nhập khóa máy Base64.")) return;

        await ResetConnectionAsync();
        SetConnectionState(ConnectionState.Connecting);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                _applicationLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));

            VerifiedMachine verified = await ConnectAndHandshakeAsync(timeout.Token);
            SetConnectionState(ConnectionState.Connected);
            ShowPage("login");
            
            if (_client is { } connectedGateway)
            {
                StartCommandPolling(connectedGateway);
            }
            SetStatus(
                $"Máy {verified.MachineName} đã xác thực. Có thể đăng nhập.",
                success: true);
        }
        catch (Exception ex)
        {
            await ResetConnectionAsync();
            SetConnectionState(ConnectionState.Disconnected);
            DisplayConnection(DescribeConnectionFailure(ex));
            throw;
        }
    }

}
