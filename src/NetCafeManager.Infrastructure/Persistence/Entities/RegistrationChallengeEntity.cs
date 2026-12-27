namespace NetCafeManager.Infrastructure.Persistence.Entities;

/// <summary>SQL representation of the registration contract owned by the Server layer.</summary>
public sealed class RegistrationChallengeEntity
{
    public Guid Id { get; set; }
    // Legacy NOT NULL columns retained by migration 007. New rows mirror Username/OtpHashBase64 here.
    public required string Identifier { get; set; }
    public required string OtpHash { get; set; }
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
