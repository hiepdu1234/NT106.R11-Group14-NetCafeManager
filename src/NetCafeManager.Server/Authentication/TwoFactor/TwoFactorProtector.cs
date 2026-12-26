using System.Security.Cryptography;
using System.Text;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Machines;

namespace NetCafeManager.Server.Authentication.TwoFactor;

/// <summary>
/// Keeps the secrets of two-factor login unreadable for someone who only has the database.
/// Its keys come from the master secret of the server but differ from those of the machines.
/// </summary>
public sealed class TwoFactorProtector
{
    private const int KeyLength = 32;
    private readonly byte[] _sealKey = new byte[KeyLength];
    private readonly byte[] _recoveryKey = new byte[KeyLength];

    public TwoFactorProtector(ReadOnlySpan<byte> masterSecret)
    {
        if (masterSecret.Length < KeyLength)
        {
            throw new ArgumentException(
                "Master secret must contain at least 32 random bytes.",
                nameof(masterSecret));
        }

        HKDF.DeriveKey(HashAlgorithmName.SHA256, masterSecret, _sealKey, default, "netcafe-two-factor:aes-gcm:v1"u8);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, masterSecret, _recoveryKey, default, "netcafe-two-factor:recovery:v1"u8);
    }

    internal string Seal(Guid accountId, ReadOnlySpan<byte> secret) =>
        SecretEnvelope.Seal(_sealKey, Context(accountId), secret);

    internal byte[]? Open(Guid accountId, string sealedSecret) =>
        SecretEnvelope.Open(_sealKey, Context(accountId), sealedSecret, Totp.SecretLength);

    internal string HashRecoveryCode(Guid accountId, string code) =>
        Convert.ToBase64String(HMACSHA256.HashData(
            _recoveryKey,
            Encoding.UTF8.GetBytes($"{accountId:N}:{code}")));

    private static byte[] Context(Guid accountId) =>
        Encoding.UTF8.GetBytes($"account:{accountId:N}");
}
