namespace NetCafeManager.Infrastructure.Persistence.Entities;

/// <summary>One row for each account that has two-factor login turned on.</summary>
public sealed class AccountTwoFactor
{
    public Guid AccountId { get; set; }
    public required string ProtectedSecretBase64 { get; set; }

    /// <summary>A code of this time step or an older one is not accepted again.</summary>
    public long LastUsedStep { get; set; }
    public DateTime EnabledAtUtc { get; set; }

    public ICollection<AccountRecoveryCode> RecoveryCodes { get; } = [];
}

public sealed class AccountRecoveryCode
{
    public long Id { get; set; }
    public Guid AccountId { get; set; }
    public required string CodeHashBase64 { get; set; }
    public DateTime? UsedAtUtc { get; set; }
}
