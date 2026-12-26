namespace NetCafeManager.Infrastructure.Persistence.Entities;

public sealed class MachineEnrollmentToken
{
    public Guid Id { get; set; }
    public required string ComputerName { get; set; }
    public required string TokenHashBase64 { get; set; }
    public Guid CreatedByAccountId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? ConsumedAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public int? ComputerId { get; set; }
    public string? DeviceType { get; set; }

    public Account CreatedByAccount { get; set; } = null!;
    public Computer? Computer { get; set; }
}
