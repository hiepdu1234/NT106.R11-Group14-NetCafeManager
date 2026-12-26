namespace NetCafeManager.Infrastructure.Persistence.Entities;

/// <summary>An administrator's decision to put one signed package on some machines.</summary>
public sealed class ClientRollout
{
    public long Id { get; set; }
    public required string Version { get; set; }
    public required string PackageSha256 { get; set; }
    public DateTime? NotBeforeUtc { get; set; }
    public Guid AdministratorAccountId { get; set; }
    public DateTime CreatedAtUtc { get; set; }

    public Account AdministratorAccount { get; set; } = null!;
    public ICollection<ClientRolloutMachine> Machines { get; } = [];
}

public sealed class ClientRolloutMachine
{
    public int ComputerId { get; set; }
    public long RolloutId { get; set; }
    public required string State { get; set; }
    public byte Percent { get; set; }
    public string? ErrorCode { get; set; }
    public DateTime ChangedAtUtc { get; set; }

    public Computer Computer { get; set; } = null!;
    public ClientRollout Rollout { get; set; } = null!;
}
