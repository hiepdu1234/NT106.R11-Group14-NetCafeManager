namespace NetCafeManager.Infrastructure.Persistence.Entities;

public sealed class SystemSettings
{
    public byte SettingsId { get; set; } = 1;
    public bool IsSystemConfigured { get; set; }
    public decimal DefaultHourlyRate { get; set; }
    public int RegistrationOtpLifetimeSeconds { get; set; } = 300;
    public int HeartbeatIntervalSeconds { get; set; } = 30;
    public int HeartbeatTimeoutSeconds { get; set; } = 60;
    public DateTime? InitializedAtUtc { get; set; }
}
