using System.Drawing;
using System.Text;

namespace NetCafeManager.Client;

/// <summary>
/// Draws the QR code of two-factor login (ISO/IEC 18004: byte mode, error correction M,
/// versions 1 to 10). Made here so that the secret is never given to a web service.
/// </summary>
internal static class QrCode
{
    private const int MaxVersion = 10;
    private const int QuietZone = 4;
    private static readonly int[] CorrectionPerBlock = [0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26];
    private static readonly int[] BlockCount = [0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5];

    internal static Bitmap Draw(string text, int moduleSize)
    {
        bool[,] modules = Encode(text);
        int size = modules.GetLength(0);
        var picture = new Bitmap((size + 2 * QuietZone) * moduleSize, (size + 2 * QuietZone) * moduleSize);
        using Graphics graphics = Graphics.FromImage(picture);
        graphics.Clear(Color.White);
        for (int row = 0; row < size; row++)
            for (int column = 0; column < size; column++)
                if (modules[row, column])
                    graphics.FillRectangle(Brushes.Black, (column + QuietZone) * moduleSize,
                        (row + QuietZone) * moduleSize, moduleSize, moduleSize);
        return picture;
    }

    /// <summary>True is a dark module; the first index is the row.</summary>
    internal static bool[,] Encode(string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text);
        int version = 1;
        while (data.Length > Capacity(version))
            if (++version > MaxVersion)
                throw new ArgumentException("The text is too long for this QR code.", nameof(text));

        int size = version * 4 + 17;
        var modules = new bool[size, size];
        var reserved = new bool[size, size];
        DrawFixedPatterns(version, modules, reserved);
        PlaceData(AddCorrection(version, Pack(version, data)), modules, reserved);

        int best = 0, bestPenalty = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            ApplyMask(mask, modules, reserved);
            DrawFormat(mask, modules, reserved);
            int penalty = Penalty(modules);
            if (penalty < bestPenalty) (best, bestPenalty) = (mask, penalty);
            ApplyMask(mask, modules, reserved); // the same mask again takes it off
        }

        ApplyMask(best, modules, reserved);
        DrawFormat(best, modules, reserved);
        return modules;
    }

    private static int Codewords(int version)
    {
        int bits = (16 * version + 128) * version + 64;
        if (version >= 2)
        {
            int alignments = version / 7 + 2;
            bits -= (25 * alignments - 10) * alignments - 55;
            if (version >= 7) bits -= 36;
        }
        return bits / 8;
    }

    private static int DataCodewords(int version) =>
        Codewords(version) - CorrectionPerBlock[version] * BlockCount[version];

    private static int LengthBits(int version) => version < 10 ? 8 : 16;

    private static int Capacity(int version) => (DataCodewords(version) * 8 - 4 - LengthBits(version)) / 8;

    private static byte[] Pack(int version, byte[] data)
    {
        var bits = new List<bool>();
        void Add(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--) bits.Add((value >> i & 1) == 1);
        }

        Add(0b0100, 4);
        Add(data.Length, LengthBits(version));
        foreach (byte value in data) Add(value, 8);
        int total = DataCodewords(version) * 8;
        Add(0, Math.Min(4, total - bits.Count));
        Add(0, (8 - bits.Count % 8) % 8);
        for (int filler = 0xEC; bits.Count < total; filler ^= 0xEC ^ 0x11) Add(filler, 8);

        var packed = new byte[total / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i]) packed[i >> 3] |= (byte)(0x80 >> (i & 7));
        return packed;
    }

    private static byte[] AddCorrection(int version, byte[] data)
    {
        int blocks = BlockCount[version], correction = CorrectionPerBlock[version];
        int shortBlocks = blocks - Codewords(version) % blocks;
        int shortLength = Codewords(version) / blocks - correction;
        byte[] divisor = Divisor(correction);
        var parts = new List<(byte[] Data, byte[] Correction)>();
        for (int i = 0, offset = 0; i < blocks; i++)
        {
            byte[] part = data[offset..(offset += shortLength + (i < shortBlocks ? 0 : 1))];
            parts.Add((part, Remainder(part, divisor)));
        }

        var result = new List<byte>();
        for (int i = 0; i <= shortLength; i++)
            result.AddRange(parts.Where(part => i < part.Data.Length).Select(part => part.Data[i]));
        for (int i = 0; i < correction; i++)
            result.AddRange(parts.Select(part => part.Correction[i]));
        return [.. result];
    }

    // Reed-Solomon over GF(256) with the polynomial 0x11D.
    private static byte Multiply(int left, int right)
    {
        int product = 0;
        for (int i = 7; i >= 0; i--)
        {
            product = product << 1 ^ (product >> 7) * 0x11D;
            product ^= (right >> i & 1) * left;
        }
        return (byte)product;
    }

    private static byte[] Divisor(int degree)
    {
        var result = new byte[degree];
        result[^1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = Multiply(result[j], root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = Multiply(root, 2);
        }
        return result;
    }

    private static byte[] Remainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (byte value in data)
        {
            int factor = value ^ result[0];
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (int i = 0; i < result.Length; i++) result[i] ^= Multiply(divisor[i], factor);
        }
        return result;
    }

    private static void DrawFixedPatterns(int version, bool[,] modules, bool[,] reserved)
    {
        int size = modules.GetLength(0);
        void Set(int row, int column, bool dark)
        {
            if (row < 0 || column < 0 || row >= size || column >= size) return;
            modules[row, column] = dark;
            reserved[row, column] = true;
        }

        for (int i = 0; i < size; i++)
        {
            Set(6, i, i % 2 == 0);
            Set(i, 6, i % 2 == 0);
        }

        foreach (var (row, column) in new[] { (3, 3), (3, size - 4), (size - 4, 3) })
            for (int y = -4; y <= 4; y++)
                for (int x = -4; x <= 4; x++)
                    Set(row + y, column + x, Math.Max(Math.Abs(x), Math.Abs(y)) is not (2 or 4));

        int[] centers = AlignmentCenters(version, size);
        for (int i = 0; i < centers.Length; i++)
            for (int j = 0; j < centers.Length; j++)
            {
                int last = centers.Length - 1;
                if ((i == 0 && j == 0) || (i == 0 && j == last) || (i == last && j == 0)) continue;
                for (int y = -2; y <= 2; y++)
                    for (int x = -2; x <= 2; x++)
                        Set(centers[i] + y, centers[j] + x, Math.Max(Math.Abs(x), Math.Abs(y)) != 1);
            }

        DrawFormat(0, modules, reserved);
        if (version < 7) return;
        int remainder = version;
        for (int i = 0; i < 12; i++) remainder = remainder << 1 ^ (remainder >> 11) * 0x1F25;
        int bits = version << 12 | remainder;
        for (int i = 0; i < 18; i++)
        {
            bool dark = (bits >> i & 1) == 1;
            Set(size - 11 + i % 3, i / 3, dark);
            Set(i / 3, size - 11 + i % 3, dark);
        }
    }

    private static int[] AlignmentCenters(int version, int size)
    {
        if (version == 1) return [];
        var centers = new int[version / 7 + 2];
        int step = (version * 4 + centers.Length * 2 + 1) / (centers.Length * 2 - 2) * 2;
        for (int i = centers.Length - 1, at = size - 7; i > 0; i--, at -= step) centers[i] = at;
        centers[0] = 6;
        return centers;
    }

    private static void DrawFormat(int mask, bool[,] modules, bool[,] reserved)
    {
        // Level M is 00, so the five data bits are the mask alone.
        int remainder = mask;
        for (int i = 0; i < 10; i++) remainder = remainder << 1 ^ (remainder >> 9) * 0x537;
        int bits = (mask << 10 | remainder) ^ 0x5412;
        int size = modules.GetLength(0);
        void Set(int row, int column, bool dark)
        {
            modules[row, column] = dark;
            reserved[row, column] = true;
        }

        for (int i = 0; i < 15; i++)
        {
            bool dark = (bits >> i & 1) == 1;
            if (i < 6) Set(i, 8, dark);
            else if (i < 8) Set(i + 1, 8, dark);
            else if (i == 8) Set(8, 7, dark);
            else Set(8, 14 - i, dark);

            if (i < 8) Set(8, size - 1 - i, dark);
            else Set(size - 15 + i, 8, dark);
        }
        Set(size - 8, 8, true);
    }

    private static void PlaceData(byte[] data, bool[,] modules, bool[,] reserved)
    {
        int size = modules.GetLength(0), bit = 0;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            bool upward = (right + 1 & 2) == 0;
            for (int i = 0; i < size; i++)
                for (int column = right; column > right - 2; column--)
                {
                    int row = upward ? size - 1 - i : i;
                    if (reserved[row, column] || bit >= data.Length * 8) continue;
                    modules[row, column] = (data[bit >> 3] >> 7 - (bit & 7) & 1) == 1;
                    bit++;
                }
        }
    }

    private static void ApplyMask(int mask, bool[,] modules, bool[,] reserved)
    {
        int size = modules.GetLength(0);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                if (!reserved[y, x])
                    modules[y, x] ^= mask switch
                    {
                        0 => (x + y) % 2 == 0,
                        1 => y % 2 == 0,
                        2 => x % 3 == 0,
                        3 => (x + y) % 3 == 0,
                        4 => (x / 3 + y / 2) % 2 == 0,
                        5 => x * y % 2 + x * y % 3 == 0,
                        6 => (x * y % 2 + x * y % 3) % 2 == 0,
                        _ => ((x + y) % 2 + x * y % 3) % 2 == 0
                    };
    }

    // The four rules of the standard: long runs, 2x2 blocks, finder look-alikes, balance.
    private static int Penalty(bool[,] modules)
    {
        int size = modules.GetLength(0), penalty = 0, dark = 0;
        for (int line = 0; line < size; line++)
            foreach (bool across in new[] { true, false })
            {
                bool At(int i) => across ? modules[line, i] : modules[i, line];
                int run = 1;
                for (int i = 1; i <= size; i++)
                {
                    if (i < size && At(i) == At(i - 1)) { run++; continue; }
                    if (run >= 5) penalty += run - 2;
                    run = 1;
                }

                for (int i = 0; i + 11 <= size; i++)
                {
                    int pattern = 0;
                    for (int j = 0; j < 11; j++) pattern = pattern << 1 | (At(i + j) ? 1 : 0);
                    if (pattern is 0b10111010000 or 0b00001011101) penalty += 40;
                }
            }

        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                if (modules[y, x]) dark++;
                if (y > 0 && x > 0 && modules[y, x] == modules[y - 1, x] &&
                    modules[y, x] == modules[y, x - 1] && modules[y, x] == modules[y - 1, x - 1])
                    penalty += 3;
            }

        return penalty + Math.Abs(dark * 20 - size * size * 10) / (size * size) * 10;
    }
}
