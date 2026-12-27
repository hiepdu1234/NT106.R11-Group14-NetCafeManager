using System.Security.Cryptography;

namespace NetCafeManager.Server.Machines;

/// <summary>
/// Seals a secret for the database with AES-256-GCM: version, nonce, tag, ciphertext in Base64.
/// The context (a machine name, an account) is authenticated, so a value copied to another row
/// cannot be opened there.
/// </summary>
internal static class SecretEnvelope
{
    private const byte FormatVersion = 1;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int HeaderLength = 1 + NonceLength + TagLength;

    internal static string Seal(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> context,
        ReadOnlySpan<byte> secret)
    {
        byte[] output = new byte[HeaderLength + secret.Length];
        output[0] = FormatVersion;
        Span<byte> nonce = output.AsSpan(1, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(
                nonce,
                secret,
                output.AsSpan(HeaderLength),
                output.AsSpan(1 + NonceLength, TagLength),
                context);
            return Convert.ToBase64String(output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(output);
        }
    }

    /// <summary>Returns null for a damaged value, another key or another context.</summary>
    internal static byte[]? Open(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> context,
        string? sealedText,
        int minimumLength)
    {
        if (string.IsNullOrWhiteSpace(sealedText))
        {
            return null;
        }

        byte[] input;
        try
        {
            input = Convert.FromBase64String(sealedText);
        }
        catch (FormatException)
        {
            return null;
        }

        try
        {
            if (input.Length < HeaderLength + minimumLength || input[0] != FormatVersion)
            {
                return null;
            }

            byte[] secret = new byte[input.Length - HeaderLength];
            try
            {
                using var aes = new AesGcm(key, TagLength);
                aes.Decrypt(
                    input.AsSpan(1, NonceLength),
                    input.AsSpan(HeaderLength),
                    input.AsSpan(1 + NonceLength, TagLength),
                    secret,
                    context);
                return secret;
            }
            catch (CryptographicException)
            {
                CryptographicOperations.ZeroMemory(secret);
                return null;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }
}
