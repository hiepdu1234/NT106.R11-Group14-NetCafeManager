using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace NetCafeManager.Infrastructure.Security;

/// <summary>
/// Time-based one-time passwords (RFC 6238) with the values every authenticator app uses by
/// default: HMAC-SHA1, 30 seconds, 6 digits.
/// </summary>
public static class Totp
{
    public const int SecretLength = 20;
    public const int Digits = 6;
    public const int PeriodSeconds = 30;

    // A phone clock may be up to 30 seconds wrong in either direction.
    private const int AcceptedDrift = 1;

    public static long StepAt(DateTimeOffset time) => time.ToUnixTimeSeconds() / PeriodSeconds;

    public static string Compute(ReadOnlySpan<byte> secret, long step, int digits = Digits)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(secret, counter, hash);

        int offset = hash[^1] & 0x0F;
        int number = BinaryPrimitives.ReadInt32BigEndian(hash[offset..]) & int.MaxValue;
        int code = number % (int)Math.Pow(10, digits);
        return code.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    /// <summary>Returns the time step the code belongs to, or null when it is wrong.</summary>
    public static long? FindStep(ReadOnlySpan<byte> secret, string code, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(code);
        byte[] given = Encoding.ASCII.GetBytes(code);
        long current = StepAt(now);
        long? found = null;

        // No early exit: the time must not tell which step matched.
        for (long step = current - AcceptedDrift; step <= current + AcceptedDrift; step++)
        {
            if (CryptographicOperations.FixedTimeEquals(
                    given,
                    Encoding.ASCII.GetBytes(Compute(secret, step))))
            {
                found = step;
            }
        }

        return found;
    }
}

/// <summary>RFC 4648 without padding, the form authenticator apps read.</summary>
public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var text = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (byte value in data)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                text.Append(Alphabet[(buffer >> bits) & 31]);
            }

            buffer &= (1 << bits) - 1;
        }

        if (bits > 0)
        {
            text.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return text.ToString();
    }

    public static byte[] Decode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var data = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (char letter in text)
        {
            int value = Alphabet.IndexOf(char.ToUpperInvariant(letter), StringComparison.Ordinal);
            if (value < 0)
            {
                throw new FormatException("Not a Base32 text.");
            }

            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                data.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }

        return [.. data];
    }
}
