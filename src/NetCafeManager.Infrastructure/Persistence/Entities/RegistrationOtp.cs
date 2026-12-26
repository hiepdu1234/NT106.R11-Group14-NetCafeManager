namespace NetCafeManager.Infrastructure.Persistence.Entities;

public sealed class RegistrationOtp
{
    public Guid Id { get; set; }
    public required string FullName { get; set; }
    public required string Username { get; set; }
    public required string Email { get; set; }
    public required string OtpHashBase64 { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime ResendAvailableAtUtc { get; set; }
    public int FailedAttempts { get; set; }
    public bool IsDelivered { get; set; }
    public bool IsUsed { get; set; }
    public string? VerificationTokenHashBase64 { get; set; }
}
