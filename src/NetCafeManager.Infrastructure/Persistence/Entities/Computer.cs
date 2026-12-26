namespace NetCafeManager.Infrastructure.Persistence.Entities;

public sealed class Computer
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public string? IpAddress { get; set; }
    public string? MacAddress { get; set; }
    public required string Status { get; set; }
    public DateTime? LastHeartbeatAtUtc { get; set; }
    public string ConnectionStatus { get; set; } = "ChuaXacDinh";
    public long StatusVersion { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public DateTime? CloudSyncedAtUtc { get; set; }
    public string? ProtectedKeyBase64 { get; set; }
    public int KeyVersion { get; set; } = 1;
    public DateTime? KeyRevokedAtUtc { get; set; }
    public string? MaintenanceReason { get; set; }
    public string? DeviceType { get; set; }

    /// <summary>What the client program said it was at the last handshake.</summary>
    public string? ProgramVersion { get; set; }

    public ICollection<UsageSession> UsageSessions { get; } = [];
    public ICollection<RemoteCommand> RemoteCommands { get; } = [];
    public ICollection<PolicyViolation> PolicyViolations { get; } = [];
    public ICollection<MachineStatusHistory> StatusHistory { get; } = [];
    public ICollection<MachineEnrollmentToken> EnrollmentTokens { get; } = [];
    public ICollection<ClientRolloutMachine> Rollouts { get; } = [];
}
