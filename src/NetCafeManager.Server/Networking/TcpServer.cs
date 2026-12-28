using NetCafeManager.Server.Authentication.TwoFactor;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Operations;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Server.Updates;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Networking;

internal sealed class TcpServer
{
    private readonly TcpListener _listener;
    private readonly AuthTcpHandler? _authHandler;
    private readonly MachineTcpHandler? _machineHandler;
    private readonly SessionTcpHandler? _sessionHandler;
    private readonly PasswordResetTcpHandler? _passwordResetHandler;
    private readonly ProductPurchaseTcpHandler? _productPurchaseHandler;
    private readonly AdminOperationsTcpHandler? _adminOperationsHandler;
    private readonly RegistrationTcpHandler? _registrationHandler;
    private readonly SetupAndEnrollmentTcpHandler? _setupHandler;
    private readonly TwoFactorTcpHandler? _twoFactorHandler;
    private readonly OperationsTcpHandler? _operationsHandler;
    private readonly UpdateTcpHandler? _updateHandler;
    private readonly ServerMetrics? _metrics;
    private readonly X509Certificate2? _serverCertificate;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _heartbeatTimeout;
    private readonly TimeSpan _heartbeatCheckInterval;
    private readonly Func<TcpConnectionContext> _connectionContextFactory;
    private readonly MachineConnectionRegistry _connections;
    private readonly AuthorizationGate _gate;
    private readonly ConnectionLimits _limits;
    private readonly ConnectionAdmission _admission;
    private readonly RequestRateLimits _requestLimits;
    private readonly SslProtocols _tlsProtocols;
    private DateTimeOffset _nextRefusalLog;
    private long _lastConnection;

    /// <summary>Stored with a session that ended because its machine was gone.</summary>
    internal const string ConnectionLostReason = "MatKetNoi";

    internal IPEndPoint? BoundEndpoint =>
        _listener.Server.IsBound
            ? (IPEndPoint)_listener.LocalEndpoint
            : null;

    public TcpServer(
        IPAddress ipAddress,
        int port,
        AuthTcpHandler? authHandler = null,
        MachineTcpHandler? machineHandler = null,
        SessionTcpHandler? sessionHandler = null,
        PasswordResetTcpHandler? passwordResetHandler = null,
        ProductPurchaseTcpHandler? productPurchaseHandler = null,
        AdminOperationsTcpHandler? adminOperationsHandler = null,
        X509Certificate2? serverCertificate = null,
        TimeProvider? timeProvider = null,
        TimeSpan? heartbeatTimeout = null,
        TimeSpan? heartbeatCheckInterval = null,
        Func<TcpConnectionContext>? connectionContextFactory = null,
        RegistrationTcpHandler? registrationHandler = null,
        SetupAndEnrollmentTcpHandler? setupHandler = null,
        AuthorizationGate? authorizationGate = null,
        ConnectionLimits? limits = null,
        MachineConnectionRegistry? connections = null,
        SslProtocols tlsProtocols = SslProtocols.None,
        TwoFactorTcpHandler? twoFactorHandler = null,
        OperationsTcpHandler? operationsHandler = null,
        ServerMetrics? metrics = null,
        UpdateTcpHandler? updateHandler = null)
    {
        _listener = new TcpListener(ipAddress, port);
        _authHandler = authHandler;
        _machineHandler = machineHandler;
        _sessionHandler = sessionHandler;
        _passwordResetHandler = passwordResetHandler;
        _productPurchaseHandler = productPurchaseHandler;
        _adminOperationsHandler = adminOperationsHandler;
        _registrationHandler = registrationHandler;
        _setupHandler = setupHandler;
        _twoFactorHandler = twoFactorHandler;
        _operationsHandler = operationsHandler;
        _updateHandler = updateHandler;
        _metrics = metrics;
        _serverCertificate = serverCertificate;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _connections = connections ?? new MachineConnectionRegistry(_timeProvider);
        // Never without a gate: a server put together without one still refuses by default.
        _gate = authorizationGate ??
            new AuthorizationGate(authHandler?.Authentication, timeProvider: _timeProvider);
        _limits = limits ?? new ConnectionLimits();
        _admission = new ConnectionAdmission(_limits);
        _requestLimits = new RequestRateLimits(_timeProvider);
        _tlsProtocols = tlsProtocols;
        _heartbeatTimeout = heartbeatTimeout ?? HeartbeatDefaults.EffectiveTimeout;
        _heartbeatCheckInterval = heartbeatCheckInterval
            ?? TimeSpan.FromSeconds(1);
        _connectionContextFactory = connectionContextFactory
            ?? (static () => new TcpConnectionContext());
        if (_heartbeatTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(heartbeatTimeout));
        }

        if (_heartbeatCheckInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(heartbeatCheckInterval));
        }
    }

    /// <param name="beforeFirstClient">
    /// Runs once the port is taken and before any client is served. Starting a second server
    /// on the same port fails before it gets here.
    /// </param>
    public async Task StartAsync(
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task>? beforeFirstClient = null)
    {
        _listener.Start();

        Console.WriteLine("TCP Server da khoi dong.");
        ServerLog.Info(
            "LISTENING",
            $"Dang lang nghe tai {_listener.LocalEndpoint}",
            ("endpoint", _listener.LocalEndpoint));

        try
        {
            if (beforeFirstClient is not null)
            {
                await beforeFirstClient(cancellationToken);
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                string address;
                try
                {
                    client =
                    await _listener.AcceptTcpClientAsync(
                        cancellationToken);
                    address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString()
                        ?? string.Empty;
                }
                catch (SocketException ex)
                {
                    // A client that gave up before it was accepted must not stop the server.
                    ServerLog.Warning(
                        "ACCEPT_FAILED",
                        $"Loi nhan ket noi: {ex.SocketErrorCode}",
                        ("socketError", ex.SocketErrorCode));
                    await Task.Delay(100, cancellationToken);
                    continue;
                }

                if (!_admission.TryEnter(address))
                {
                    client.Dispose();
                    LogRefusedConnection(address);
                    continue;
                }

                // Xu ly nhieu Client dong thoi
                _ = ServeClientAsync(
                    client,
                    address,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            ServerLog.Info("STOPPING", "Server dang dung...");
        }
        finally
        {
            _listener.Stop();
        }
    }

    // A flood of refused connections must not become a flood of log lines.
    private void LogRefusedConnection(string address)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (now >= _nextRefusalLog)
        {
            _nextRefusalLog = now.AddSeconds(10);
            ServerLog.Warning(
                "CONNECTION_REFUSED",
                $"Qua gioi han so ket noi, tu choi {address}.",
                ("address", address));
        }
    }

    private async Task ServeClientAsync(
        TcpClient client,
        string address,
        CancellationToken cancellationToken)
    {
        _metrics?.ConnectionOpened();
        try
        {
            await HandleClientAsync(client, address, cancellationToken);
        }
        finally
        {
            _metrics?.ConnectionClosed();
            _admission.Leave(address);
        }
    }

    private async Task HandleClientAsync(
        TcpClient client,
        string remoteIpAddress,
        CancellationToken cancellationToken)
    {
        using (client)
        {
            TcpConnectionContext context = _connectionContextFactory()
                ?? throw new InvalidOperationException(
                    "Connection context factory khong duoc tra ve null.");
            context.RemoteIpAddress = remoteIpAddress;
            var scope = new LogScope(Interlocked.Increment(ref _lastConnection), context);
            ServerLog.Scope = scope;
            var connected = System.Diagnostics.Stopwatch.StartNew();
            int served = 0;
            ServerLog.Info("CONNECTION_OPENED", "Co Client vua ket noi!", ("address", remoteIpAddress));
            var connection = new MachineConnection(client, context, _timeProvider);
            bool secured = _serverCertificate is null;
            bool registered = false;
            using var connectionCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);
            Task heartbeatMonitor = MonitorHeartbeatAsync(
                connection,
                connectionCancellation.Token);

            try
            {
                Stream stream = client.GetStream();
                if (_serverCertificate is not null)
                {
                    var secureStream = new SslStream(
                        stream,
                        leaveInnerStreamOpen: false);
                    using var handshakeLimit = new CancellationTokenSource(
                        _limits.TlsHandshake,
                        _timeProvider);
                    using var handshakeCancellation =
                        CancellationTokenSource.CreateLinkedTokenSource(
                            connectionCancellation.Token,
                            handshakeLimit.Token);
                    await secureStream.AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _serverCertificate,
                            ClientCertificateRequired = false,
                            EnabledSslProtocols = _tlsProtocols,
                            CertificateRevocationCheckMode =
                                X509RevocationMode.NoCheck
                        },
                        handshakeCancellation.Token);
                    if (!TlsPolicy.IsAccepted(secureStream.SslProtocol))
                    {
                        throw new AuthenticationException("TLS version below 1.2.");
                    }

                    secured = true;
                    connection.TlsCompleted();
                    ServerLog.Info(
                        "TLS",
                        $"TLS {secureStream.SslProtocol}, cipher " +
                        $"{secureStream.NegotiatedCipherSuite}, tu {remoteIpAddress}",
                        ("protocol", secureStream.SslProtocol),
                        ("cipher", secureStream.NegotiatedCipherSuite));
                    stream = secureStream;
                }

                using (stream)
                {

                    while (!cancellationToken.IsCancellationRequested)
                    {
                        NetworkMessage? request =
                            await FrameProtocol.ReceiveAsync(
                                stream,
                                connectionCancellation.Token);

                        // Client dong ket noi
                        if (request is null)
                        {
                            break;
                        }

                        connection.RequestReceived();
                        var elapsed = System.Diagnostics.Stopwatch.StartNew();
                        ServerLog.Scope = scope with
                        {
                            RequestId = NetworkLogMetadata.SafeId(request.Id),
                            RequestType = NetworkLogMetadata.SafeType(request.Type)
                        };

                        // More than a hundred pieces for one machine would push all else away.
                        bool shown = request.Type != NetworkMessageTypes.MachineUpdateDownload;
                        if (shown)
                        {
                            Console.WriteLine("TCP request " + NetworkLogMetadata.Format(request));
                        }

                        if (context.TakeRevocation() is { } revocation)
                        {
                            await ApplyRevocationAsync(
                                context,
                                revocation,
                                connectionCancellation.Token);
                        }

                        NetworkMessage response = await DispatchOrReportBusyAsync(
                            request,
                            context,
                            remoteIpAddress,
                            connectionCancellation.Token);

                        if (!registered && context.VerifiedMachine is { } machine)
                        {
                            // Before the reply: the client may log in as soon as it has it.
                            registered = true;
                            await TakeOverMachineAsync(
                                connection,
                                machine.ComputerId,
                                connectionCancellation.Token);
                        }

                        // Gui phan hoi cho Client
                        try
                        {
                            await FrameProtocol.SendAsync(
                                stream,
                                response,
                                connectionCancellation.Token,
                                FrameProtocol.MaxResponseSize);
                        }
                        catch (InvalidDataException)
                        {
                            // Too long, and nothing has been sent yet: say so instead of closing.
                            response = NetworkResponseFactory.Error(
                                request,
                                "RESPONSE_TOO_LARGE",
                                "Danh sách quá dài để gửi trong một lần.");
                            await FrameProtocol.SendAsync(
                            stream,
                            response,
                            connectionCancellation.Token);
                        }

                        connection.ResponseSent();
                        _metrics?.RequestServed(elapsed.Elapsed);
                        if (shown)
                        {
                            Console.WriteLine($"TCP response {NetworkLogMetadata.Format(response)} elapsedMs={elapsed.ElapsedMilliseconds}");
                        }

                        RequestLog.Served(request, response, elapsed.Elapsed);
                        served++;
                        ServerLog.Scope = scope;
                    }
                }
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                // Server dang dung
            }
            catch (Exception ex)
            {
                if (!secured)
                {
                    ServerLog.Warning(
                        "TLS_FAILED",
                        $"TLS khong thanh cong, tu {remoteIpAddress}: {ex.GetType().Name}",
                        ("reason", ex.GetType().Name));
                }
                else
                {
                    RequestLog.ConnectionFailed(ex);
                }
            }
            finally
            {
                ServerLog.Scope = scope;
                connection.MarkClosing();
                connectionCancellation.Cancel();
                try
                {
                    await heartbeatMonitor;
                }
                catch (OperationCanceledException)
                {
                    // Ket noi da dong hoac Server dang dung.
                }

                using var cleanupTimeout =
                    new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    if (_sessionHandler is not null)
                    {
                        await _sessionHandler.EndOnDisconnectAsync(
                            context,
                            ConnectionLostReason,
                            cleanupTimeout.Token);
                    }

                    if (_authHandler is not null &&
                        (context.SessionToken is not null || context.PendingLogin is not null))
                    {
                        _ = await _authHandler.HandleAsync(
                            new NetworkMessage(
                                Guid.NewGuid().ToString("N"),
                                NetworkMessageTypes.AuthLogout,
                                context.VerifiedMachine?.MachineName,
                                null,
                                default),
                            context,
                            cleanupTimeout.Token);
                    }

                }
                catch (Exception ex)
                {
                    ServerLog.Error("CLEANUP_FAILED", $"Loi don dep ket noi: {ex.GetType().Name}", ex);
                }

                try
                {
                    if (_machineHandler is not null)
                    {
                        using var machineCleanupTimeout =
                            new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await _connections.ReleaseAsync(
                            connection,
                            () => _machineHandler.MarkDisconnectedAsync(
                            context,
                            machineCleanupTimeout.Token),
                            machineCleanupTimeout.Token);
                    }
                }
                catch (Exception ex)
                {
                    ServerLog.Error("CLEANUP_FAILED", $"Loi cap nhat MatKetNoi: {ex.GetType().Name}", ex);
                }

                connection.MarkCleanedUp();
            }

            ServerLog.Info(
                "CONNECTION_CLOSED",
                "Client da ngat ket noi.",
                ("seconds", (long)connected.Elapsed.TotalSeconds),
                ("requests", served));
        }
    }

    private async Task ApplyRevocationAsync(
        TcpConnectionContext context,
        AccessRevocation revocation,
        CancellationToken cancellationToken)
    {
        try
        {
            // Usually ended already; this one catches a session opened at the same moment.
            if (_sessionHandler is not null)
            {
                await _sessionHandler.EndOnDisconnectAsync(
                    context,
                    revocation.EndReason,
                    cancellationToken);
            }
        }
        finally
        {
            context.ClearAuthentication();
            context.RevocationNotice = revocation.Message;
        }
    }

    private async Task TakeOverMachineAsync(
        MachineConnection connection,
        int computerId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (await _connections.RegisterAsync(connection, computerId, cancellationToken) &&
                _machineHandler is not null)
            {
                await _machineHandler.ConfirmConnectedAsync(
                    connection.Context,
                    cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The machine is verified; the next heartbeat repairs its stored state.
            ServerLog.Error("CONNECTION_NOT_REPLACED", $"Loi thay the ket noi cu: {ex.GetType().Name}", ex);
        }
    }

    private async Task MonitorHeartbeatAsync(
        MachineConnection connection,
        CancellationToken cancellationToken)
    {
        TcpConnectionContext context = connection.Context;
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(
                _heartbeatCheckInterval,
                _timeProvider,
                cancellationToken);

            if (HeartbeatTimeoutPolicy.IsTimedOut(
                    context.LastHeartbeatReceivedAt,
                    _timeProvider.GetUtcNow(),
                    _heartbeatTimeout))
            {
                ServerLog.Warning("HEARTBEAT_TIMEOUT", "Heartbeat timeout; closing connection.");
            }
            else if (_connections.IsReplaced(connection))
            {
                ServerLog.Info("SILENT_CONNECTION_CLOSED", "Machine uses a newer connection; closing the silent one.");
            }
            else if (connection.IsUnverifiedTooLong(_limits))
            {
                ServerLog.Warning(
                    "MACHINE_NOT_PROVED",
                    "Connection did not prove its machine in time; closing it.",
                    ("address", context.RemoteIpAddress));
            }
            else
            {
                continue;
            }

            connection.Close();
            return;
        }
    }

    // Plain reads: safe to run again as a whole. Services that write retry by themselves.
    private static readonly HashSet<string> ReadOnlyRequests = new(StringComparer.Ordinal)
    {
        NetworkMessageTypes.MachineHandshakeBegin,
        NetworkMessageTypes.SessionGetActive,
        NetworkMessageTypes.ProductList,
        NetworkMessageTypes.AdminCustomerList,
        NetworkMessageTypes.AdminHourPackageList,
        NetworkMessageTypes.AdminTopUpHistory,
        NetworkMessageTypes.AdminInventoryList,
        NetworkMessageTypes.AdminInvoiceList,
        NetworkMessageTypes.AdminInvoiceSessionList,
        NetworkMessageTypes.AdminRefundHistory,
        NetworkMessageTypes.AdminMachineList,
        NetworkMessageTypes.AdminMachineHistoryList,
        NetworkMessageTypes.AdminRemoteCommandHistory,
        NetworkMessageTypes.AdminBlockPolicyList,
        NetworkMessageTypes.AdminViolationList,
        NetworkMessageTypes.AdminStatisticsOverview,
        NetworkMessageTypes.AdminAuditList,
        NetworkMessageTypes.AdminCloudSyncStatus,
        NetworkMessageTypes.AdminUpdateOverview
    };

    private async Task<NetworkMessage> DispatchOrReportBusyAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        string? remoteIpAddress,
        CancellationToken cancellationToken)
    {
        // Before the retries below, so that one request counts once.
        if (_requestLimits.Check(request, remoteIpAddress ?? string.Empty) is { } refused)
        {
            return refused;
        }

        try
        {
            return ReadOnlyRequests.Contains(request.Type)
                ? await SqlConcurrency.RetryAsync(
                    () => DispatchAsync(request, context, remoteIpAddress, cancellationToken),
                    cancellationToken)
                : await DispatchAsync(request, context, remoteIpAddress, cancellationToken);
        }
        catch (Exception ex) when (SqlConcurrency.IsLockConflict(ex))
        {
            // A lock conflict says nothing about this connection. Closing it would end
            // the customer's session, so report the failure and keep serving.
            ServerLog.Error("SQL_LOCK_CONFLICT", $"SQL lock conflict not resolved, type={request.Type}", ex);
            return NetworkResponseFactory.Error(
                request,
                "SERVER_BUSY",
                "Máy chủ đang bận, yêu cầu chưa được xác nhận. Vui lòng kiểm tra lại rồi thử lại.");
        }
    }

    private async Task<NetworkMessage> DispatchAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        string? remoteIpAddress,
        CancellationToken cancellationToken)
    {
        NetworkMessage? response = ProtocolGuard.Check(request, context)
            ?? await _gate.CheckAsync(
                request,
                context,
                cancellationToken);

        if (response is null && _setupHandler is not null)
        {
            response = await _setupHandler.HandleAsync(
                request,
                context,
                remoteIpAddress,
                cancellationToken);
        }

        if (response is null && _machineHandler is not null)
        {
            response = await _machineHandler.HandleAsync(
                request,
                context,
                remoteIpAddress,
                cancellationToken);
        }

        if (response is null && _registrationHandler is not null)
        {
            response = await _registrationHandler.HandleAsync(request, context, cancellationToken);
        }

        if (response is null && _passwordResetHandler is not null)
        {
            response = await _passwordResetHandler.HandleAsync(
                request,
                context,
                cancellationToken);
        }

        if (response is null && _sessionHandler is not null)
        {
            if (request.Type == NetworkMessageTypes.AuthLogout)
            {
                await _sessionHandler.EndOnDisconnectAsync(
                    context,
                    "DangXuat",
                    cancellationToken);
            }

            response = await _sessionHandler.HandleAsync(
                request,
                context,
                cancellationToken);
        }

        if (response is null && _productPurchaseHandler is not null)
        {
            response = await _productPurchaseHandler.HandleAsync(
                request, context, cancellationToken);
        }

        if (response is null && _twoFactorHandler is not null)
        {
            response = await _twoFactorHandler.HandleAsync(
                request, context, cancellationToken);
        }

        if (response is null && _operationsHandler is not null)
        {
            response = await _operationsHandler.HandleAsync(
                request, context, cancellationToken);
        }

        if (response is null && _updateHandler is not null)
        {
            response = await _updateHandler.HandleAsync(
                request, context, cancellationToken);
        }

        if (response is null && _adminOperationsHandler is not null)
        {
            response = await _adminOperationsHandler.HandleAsync(
                request, context, cancellationToken);
        }

        if (response is null && _authHandler is not null)
        {
            response = await _authHandler.HandleAsync(
                request,
                context,
                cancellationToken);
        }

        return response ?? NetworkResponseFactory.Error(
            request,
            "E001",
            "Lệnh chưa được hỗ trợ.");
    }
}
