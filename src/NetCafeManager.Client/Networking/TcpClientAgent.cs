using NetCafeManager.Shared.Authentication;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Networking;

internal sealed class TcpClientAgent : IAsyncDisposable
{
    private TcpClient? _client;
    private Stream? _stream;

    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly object _disposeSync = new();
    private CancellationTokenSource? _heartbeatCancellation;
    private Task? _heartbeatTask;
    private Task? _disposeTask;
    private int _heartbeatStarted;
    private int _disposeStarted;
    private bool _transportFailed; // guarded by _requestLock
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _queueTimeout;
    private readonly TimeSpan _requestTimeout;

    private readonly TimeSpan _otpReplyTimeout;

    internal TcpClientAgent(TimeSpan? connectTimeout = null, TimeSpan? queueTimeout = null,
        TimeSpan? requestTimeout = null)
    {
        _connectTimeout = connectTimeout ?? ClientTimeouts.Connect;
        _queueTimeout = queueTimeout ?? ClientTimeouts.Queue;
        _requestTimeout = requestTimeout ?? ClientTimeouts.Reply;
        _otpReplyTimeout = requestTimeout ?? ClientTimeouts.OtpReply;
    }

    public event Action<TcpClientAgent, Exception>? HeartbeatFailed;
    public event Action<TcpClientAgent, SessionBalanceStatus>? BalanceStatusChanged;
    public event Action<TcpClientAgent, MachineHeartbeatAck>? HeartbeatReceived;

    internal bool HasTransportFailed => Volatile.Read(ref _transportFailed);

    /// <summary>Agreed with the server; written on every message, heartbeats included.</summary>
    internal int? ProtocolVersion { get; set; }

    public bool IsDisposed => Volatile.Read(ref _disposeStarted) == 1;

    public async Task ConnectAsync(
        string serverIp,
        int port,
        CancellationToken cancellationToken = default,
        bool useTls = false,
        string? expectedCertificateSha256 = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        using var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectDeadline.CancelAfter(_connectTimeout);
        CancellationToken connectToken = connectDeadline.Token;
        TcpClient client = new();
        if (Interlocked.CompareExchange(ref _client, client, null) is not null)
        {
            client.Dispose();
            throw new InvalidOperationException("Client đã có kết nối TCP.");
        }

        try
        {
            await client.ConnectAsync(serverIp, port, connectToken)
                .ConfigureAwait(false);
            connectToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            Stream stream = client.GetStream();
            if (useTls)
            {
                string? expected = NormalizeThumbprint(expectedCertificateSha256);
                bool certificateRejected = false;
                var secureStream = new SslStream(
                    stream,
                    leaveInnerStreamOpen: false,
                    (_, certificate, _, policyErrors) =>
                    {
                        bool accepted = ValidateServerCertificate(certificate, policyErrors, expected);
                        certificateRejected = !accepted;
                        return accepted;
                    });
                try
                {
                    await secureStream.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = serverIp,
                        EnabledSslProtocols =
                            SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode =
                            X509RevocationMode.NoCheck
                    },
                    connectToken).ConfigureAwait(false);
                }
                catch (System.Security.Authentication.AuthenticationException ex) when (certificateRejected)
                {
                    secureStream.Dispose();
                    throw new ServerCertificateRejectedException(ex);
                }
                catch
                {
                    secureStream.Dispose();
                    throw;
                }
                stream = secureStream;
            }
            connectToken.ThrowIfCancellationRequested();
            _stream = stream;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && connectDeadline.IsCancellationRequested)
        {
            Interlocked.CompareExchange(ref _client, null, client);
            client.Dispose();
            throw new TimeoutException("Quá thời gian thiết lập TCP/TLS.");
        }
        catch
        {
            Interlocked.CompareExchange(ref _client, null, client);
            client.Dispose();
            throw;
        }
    }

    public async Task<NetworkMessage> SendRequestAsync(
        NetworkMessage request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (!await _requestLock.WaitAsync(_queueTimeout, cancellationToken).ConfigureAwait(false))
            throw new TimeoutException("Quá thời gian chờ gửi yêu cầu TCP.");

        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_transportFailed) throw new IOException("Kết nối TCP không còn hợp lệ.");
            Stream stream = _stream
                ?? throw new InvalidOperationException("Client chưa kết nối Server.");
            request = request with { ProtocolVersion = request.ProtocolVersion ?? ProtocolVersion };

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            timeout.CancelAfter(request.Type == RegistrationMessageTypes.RequestOtp
                ? _otpReplyTimeout
                : _requestTimeout);

            try
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                System.Diagnostics.Debug.WriteLine("TCP request " + NetworkLogMetadata.Format(request));
                await FrameProtocol.SendAsync(stream, request, timeout.Token)
                    .ConfigureAwait(false);
                NetworkMessage? response = await FrameProtocol.ReceiveAsync(
                    stream,
                    timeout.Token,
                    FrameProtocol.MaxResponseSize).ConfigureAwait(false);

                if (response is null)
                {
                    throw new EndOfStreamException("Server đã đóng kết nối.");
                }

                if (!string.Equals(response.ReplyTo, request.Id, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Response không khớp RequestId.");
                }

                System.Diagnostics.Debug.WriteLine($"TCP response {NetworkLogMetadata.Format(response)} elapsedMs={elapsed.ElapsedMilliseconds}");
                return response;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                Volatile.Write(ref _transportFailed, true);
                _client?.Dispose();
                throw new RequestTransportTimeoutException();
            }
            catch
            {
                // A partial frame or missing reply makes this stream unsafe to reuse.
                Volatile.Write(ref _transportFailed, true);
                _client?.Dispose();
                throw;
            }
        }
        finally
        {
            _requestLock.Release();
        }
    }


    public void StartHeartbeat(string machineName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineName);

        lock (_disposeSync)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            if (_stream is null)
            {
                throw new InvalidOperationException(
                    "Client chưa kết nối Server.");
            }

            if (HasTransportFailed)
            {
                throw new InvalidOperationException(
                    "Kết nối hiện tại đã gặp lỗi.");
            }

            if (Interlocked.CompareExchange(
                    ref _heartbeatStarted, 1, 0) != 0)
            {
                throw new InvalidOperationException(
                    "Heartbeat đã được khởi động.");
            }

            var cancellation = new CancellationTokenSource();

            _heartbeatCancellation = cancellation;

            _heartbeatTask = RunHeartbeatAsync(
                machineName.Trim(),
                cancellation.Token);
        }
    }


    private async Task RunHeartbeatAsync(
        string machineName,
        CancellationToken cancellationToken)
    {
        try
        {
            TimeSpan delay = HeartbeatDefaults.Interval;
            while (true)
            {
                await Task.Delay(delay, cancellationToken)
                    .ConfigureAwait(false);
                long dueAt = System.Diagnostics.Stopwatch.GetTimestamp();

                var request = new NetworkMessage(
                    Guid.NewGuid().ToString("N"),
                    NetworkMessageTypes.MachineHeartbeat,
                    machineName,
                    null,
                    JsonSerializer.SerializeToElement(
                        new MachineHeartbeatRequest(DateTimeOffset.UtcNow)));

                NetworkMessage response = await SendRequestAsync(
                    request,
                    cancellationToken).ConfigureAwait(false);
                SessionResult<MachineHeartbeatAck>? result =
                    response.Data.Deserialize<SessionResult<MachineHeartbeatAck>>(
                        new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (response.Type != NetworkMessageTypes.CommandResult ||
                    result?.IsSuccess != true ||
                    result.Value is null)
                {
                    throw new InvalidDataException(
                        "Phản hồi Heartbeat từ Server không hợp lệ.");
                }

                if (result.Value is { } acknowledgement)
                {
                    HeartbeatReceived?.Invoke(this, acknowledgement);
                    if (acknowledgement.BalanceStatus is { } balanceStatus)
                    {
                        BalanceStatusChanged?.Invoke(this, balanceStatus);
                    }
                }

                // Count from when this one was due, not from its reply: the server drops a
                // machine it has not heard from for 65 seconds, so waiting must not add up.
                delay = HeartbeatDefaults.Interval -
                    System.Diagnostics.Stopwatch.GetElapsedTime(dueAt);
                if (delay < TimeSpan.Zero)
                {
                    delay = TimeSpan.Zero;
                }
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            // Heartbeat được hủy khi kết nối bị thay thế hoặc ứng dụng đóng.
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Socket có thể đóng đồng thời với thao tác hủy heartbeat.
        }
        catch (Exception exception)
        {
            try
            {
                HeartbeatFailed?.Invoke(this, exception);
            }
            catch
            {
                // Lỗi của callback UI không được làm lỗi tác vụ heartbeat.
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private static bool ValidateServerCertificate(
        X509Certificate? certificate,
        SslPolicyErrors policyErrors,
        string? expectedSha256)
    {
        if (certificate is null)
        {
            return false;
        }

        if (expectedSha256 is null)
        {
            return policyErrors == SslPolicyErrors.None;
        }

        using var certificate2 = new X509Certificate2(certificate);
        string actual = NormalizeThumbprint(
            certificate2.GetCertHashString(HashAlgorithmName.SHA256))!;
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(actual),
            Convert.FromHexString(expectedSha256));
    }

    private static string? NormalizeThumbprint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string normalized = string.Concat(
            value.Where(Uri.IsHexDigit)).ToUpperInvariant();
        if (normalized.Length != 64)
        {
            throw new InvalidOperationException(
                "Dấu vân tay chứng thư phải là SHA-256 gồm 64 ký tự hex.");
        }

        return normalized;
    }

    private async Task DisposeCoreAsync()
    {
        Interlocked.Exchange(ref _disposeStarted, 1);

        CancellationTokenSource? heartbeatCancellation =
            Interlocked.Exchange(ref _heartbeatCancellation, null);
        Task? heartbeatTask = Interlocked.Exchange(ref _heartbeatTask, null);

        try
        {
            heartbeatCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Một luồng khác đã hoàn tất việc giải phóng.
        }

        // Đóng socket để giải phóng cả request đang chờ đọc/ghi.
        _stream?.Dispose();
        _client?.Dispose();

        if (heartbeatTask is not null)
        {
            try
            {
                await heartbeatTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Đã hủy heartbeat có chủ đích.
            }
        }

        // Chờ mọi request đang chạy thoát khỏi vùng đọc/ghi trước khi kết thúc.
        await _requestLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _stream = null;
            _client = null;
        }
        finally
        {
            _requestLock.Release();
        }

        heartbeatCancellation?.Dispose();
    }
}

// IOException keeps existing transport failure/reconnect paths active.
internal sealed class RequestTransportTimeoutException : IOException
{
    internal RequestTransportTimeoutException() : base("Quá thời gian gửi hoặc nhận phản hồi TCP.") { }
}
