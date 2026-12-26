using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace NetCafeManager.Server.Sync;

public sealed record SupabaseSyncWriteResult(
    bool IsSuccess,
    bool WasApplied,
    string? ErrorSummary = null);

public interface ISupabaseMachineSyncClient
{
    Task<SupabaseSyncWriteResult> UpsertMachineStatusAsync(
        MachineSyncEventPayload payload,
        Guid outboxEventId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Calls the version-guarded Supabase PostgREST RPC endpoint
/// /rest/v1/rpc/upsert_netcafe_machine_status so stale out-of-order events
/// never overwrite newer workstation status rows in the cloud.
/// </summary>
public sealed class SupabasePostgrestMachineSyncClient : ISupabaseMachineSyncClient, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly SupabaseSyncOptions _options;

    public SupabasePostgrestMachineSyncClient(
        SupabaseSyncOptions options,
        HttpClient? httpClient = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (httpClient is null)
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    public async Task<SupabaseSyncWriteResult> UpsertMachineStatusAsync(
        MachineSyncEventPayload payload,
        Guid outboxEventId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var rpcUri = new Uri(_options.BaseUri, "rest/v1/rpc/upsert_netcafe_machine_status");
        var rpcBody = new
        {
            p_event_id = outboxEventId,
            p_computer_id = payload.ComputerId,
            p_computer_name = payload.ComputerName,
            p_status = payload.Status,
            p_connection_status = payload.ConnectionStatus,
            p_status_version = payload.StatusVersion,
            p_ip_address = payload.IpAddress,
            p_last_heartbeat_at_utc = payload.LastHeartbeatAtUtc,
            p_maintenance_reason = payload.MaintenanceReason,
            p_updated_at_utc = payload.UpdatedAtUtc
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, rpcUri)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(rpcBody, JsonOptions),
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add("apikey", _options.ServiceKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ServiceKey);
        request.Headers.Add("X-Idempotency-Key", outboxEventId.ToString("D"));

        try
        {
            using HttpResponseMessage response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return new SupabaseSyncWriteResult(
                    IsSuccess: false,
                    WasApplied: false,
                    ErrorSummary: $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase ?? "Supabase error"})");
            }

            string responseText = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            bool applied = !string.Equals(responseText, "false", StringComparison.OrdinalIgnoreCase);
            return new SupabaseSyncWriteResult(IsSuccess: true, WasApplied: applied);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new SupabaseSyncWriteResult(
                IsSuccess: false,
                WasApplied: false,
                ErrorSummary: $"Network unavailable ({ex.GetType().Name})");
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
