using System.Security.Cryptography;
using System.Text;

namespace NetCafeManager.Server.Machines;

/// <summary>
/// Domain-separated cryptographic protector for workstation keys at rest (AES-256-GCM
/// bound to machine name as AAD) and one-time enrollment tokens (HMAC-SHA256).
/// </summary>
public sealed class MachineKeyProtector : IDisposable
{
    private const int KeyLength = 32;
    private const string EnrollmentAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly object _gate = new();
    private byte[]? _wrapKey;
    private byte[]? _enrollmentHmacKey;

    public MachineKeyProtector(ReadOnlySpan<byte> masterSecret)
    {
        if (masterSecret.Length < KeyLength)
        {
            throw new ArgumentException(
                "Master secret must contain at least 32 random bytes.",
                nameof(masterSecret));
        }

        _wrapKey = new byte[KeyLength];
        HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            masterSecret,
            _wrapKey,
            salt: default,
            info: "netcafe-machine-key:aes-gcm:v1"u8);

        _enrollmentHmacKey = new byte[KeyLength];
        HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            masterSecret,
            _enrollmentHmacKey,
            salt: default,
            info: "netcafe-machine-enrollment:hmac:v1"u8);
    }

    public string ProtectKey(string computerName, ReadOnlySpan<byte> rawMachineKey)
    {
        if (string.IsNullOrWhiteSpace(computerName))
        {
            throw new ArgumentException("Computer name is required.", nameof(computerName));
        }

        if (rawMachineKey.Length < KeyLength)
        {
            throw new ArgumentException("Machine key must be at least 32 bytes.", nameof(rawMachineKey));
        }

        byte[] wrapKey = CopySecret(isWrapKey: true);
        try
        {
            return SecretEnvelope.Seal(wrapKey, BuildAad(computerName), rawMachineKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }
    }

    public bool TryUnprotectKey(string computerName, string? protectedKeyBase64, out byte[] rawMachineKey)
    {
        rawMachineKey = [];
        if (string.IsNullOrWhiteSpace(computerName) || string.IsNullOrWhiteSpace(protectedKeyBase64))
        {
            return false;
        }

        byte[] wrapKey = CopySecret(isWrapKey: true);
        try
        {
            if (SecretEnvelope.Open(
                    wrapKey,
                    BuildAad(computerName),
                    protectedKeyBase64,
                    KeyLength) is not { } plaintext)
            {
                return false;
            }

            rawMachineKey = plaintext;
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }
    }

    public static string GenerateEnrollmentCode()
    {
        Span<char> chars = stackalloc char[19];
        int index = 0;
        for (int group = 0; group < 4; group++)
        {
            if (group > 0)
            {
                chars[index++] = '-';
            }

            for (int i = 0; i < 4; i++)
            {
                chars[index++] = EnrollmentAlphabet[RandomNumberGenerator.GetInt32(EnrollmentAlphabet.Length)];
            }
        }

        return new string(chars);
    }

    public static string NormalizeEnrollmentCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(16);
        foreach (char ch in code)
        {
            if (ch is '-' or ' ')
            {
                continue;
            }

            builder.Append(char.ToUpperInvariant(ch));
        }

        return builder.ToString();
    }

    public string HashEnrollmentCode(string computerName, string normalizedCode)
    {
        byte[] hmacKey = CopySecret(isWrapKey: false);
        byte[] input = Encoding.UTF8.GetBytes(
            $"netcafe-enrollment:v1:{computerName.Trim().ToUpperInvariant()}:{normalizedCode}");
        try
        {
            return Convert.ToBase64String(HMACSHA256.HashData(hmacKey, input));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hmacKey);
            CryptographicOperations.ZeroMemory(input);
        }
    }

    public static bool FixedTimeHashEquals(string expectedBase64, string actualBase64)
    {
        byte[]? expected = null;
        byte[]? actual = null;
        try
        {
            expected = Convert.FromBase64String(expectedBase64);
            actual = Convert.FromBase64String(actualBase64);
            return expected.Length == 32 &&
                   actual.Length == 32 &&
                   CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
        finally
        {
            if (expected is not null) CryptographicOperations.ZeroMemory(expected);
            if (actual is not null) CryptographicOperations.ZeroMemory(actual);
        }
    }

    private static byte[] BuildAad(string computerName) =>
        Encoding.UTF8.GetBytes($"computer:{computerName.Trim().ToUpperInvariant()}");

    private byte[] CopySecret(bool isWrapKey)
    {
        lock (_gate)
        {
            byte[]? source = isWrapKey ? _wrapKey : _enrollmentHmacKey;
            ObjectDisposedException.ThrowIf(source is null, this);
            return (byte[])source.Clone();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_wrapKey is not null)
            {
                CryptographicOperations.ZeroMemory(_wrapKey);
                _wrapKey = null;
            }

            if (_enrollmentHmacKey is not null)
            {
                CryptographicOperations.ZeroMemory(_enrollmentHmacKey);
                _enrollmentHmacKey = null;
            }
        }
    }
}
