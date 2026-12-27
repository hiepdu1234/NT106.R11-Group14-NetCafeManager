using System.Globalization;
using System.Text.Json;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;

namespace NetCafeManager.Server.Sync;

public sealed record MachineSyncEventPayload(
    int ComputerId,
    string ComputerName,
    string Status,
    string ConnectionStatus,
    long StatusVersion,
    string? IpAddress,
    DateTimeOffset? LastHeartbeatAtUtc,
    string? MaintenanceReason,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Stages durable SYNC_OUTBOX rows inside the same NetCafeDbContext transaction
/// that mutates workstation state. Never includes machine keys or secrets.
/// </summary>
public static class MachineSyncOutboxRecorder
{
    public const string AggregateType = "Computer";
    public const string DefaultEventType = "MachineStatusChanged";

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public static SyncOutbox StageChange(
        NetCafeDbContext db,
        Computer computer,
        DateTime utcNow,
        string eventType = DefaultEventType,
        string? connectionStatus = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(computer);
        if (computer.Id <= 0)
        {
            throw new InvalidOperationException(
                "Computer must have a persisted identity before staging an outbox event.");
        }

        DateTime normalizedNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        if (!string.IsNullOrWhiteSpace(connectionStatus))
        {
            computer.ConnectionStatus = connectionStatus;
        }

        computer.StatusVersion = Math.Max(0L, computer.StatusVersion) + 1L;
        computer.UpdatedAtUtc = normalizedNow;

        var payload = new MachineSyncEventPayload(
            computer.Id,
            computer.Name,
            computer.Status,
            computer.ConnectionStatus,
            computer.StatusVersion,
            computer.IpAddress,
            computer.LastHeartbeatAtUtc is null
                ? null
                : new DateTimeOffset(DateTime.SpecifyKind(computer.LastHeartbeatAtUtc.Value, DateTimeKind.Utc)),
            computer.MaintenanceReason,
            new DateTimeOffset(normalizedNow));

        var outbox = new SyncOutbox
        {
            Id = Guid.NewGuid(),
            AggregateType = AggregateType,
            AggregateId = computer.Id.ToString(CultureInfo.InvariantCulture),
            AggregateVersion = computer.StatusVersion,
            EventType = string.IsNullOrWhiteSpace(eventType) ? DefaultEventType : eventType.Trim(),
            PayloadJson = JsonSerializer.Serialize(payload, JsonOptions),
            CreatedAtUtc = normalizedNow,
            AttemptCount = 0
        };

        db.SyncOutbox.Add(outbox);
        return outbox;
    }
}
