namespace NetCafeManager.Infrastructure.Persistence.Entities;

public sealed class SyncOutbox
{
    public Guid Id { get; set; }
    public required string AggregateType { get; set; }
    public required string AggregateId { get; set; }
    public long AggregateVersion { get; set; }
    public required string EventType { get; set; }
    public required string PayloadJson { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? ProcessedAtUtc { get; set; }
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
}
