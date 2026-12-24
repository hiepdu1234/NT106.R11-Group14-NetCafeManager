namespace NetCafeManager.Infrastructure.Persistence.Entities;

public sealed class RegistrationOtp
{
    public Guid Id { get; set; }
    public required string Identifier { get; set; }
    public required string Email { get; set; }
    public required string OtpHash { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public int FailedAttempts { get; set; }
    public DateTime ResendAvailableAtUtc { get; set; }
    public bool IsUsed { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
