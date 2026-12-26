using System.Text;

/// <summary>
/// Reads a perfect QR code with error correction M, versions 1 to 10. Written from the tables of
/// the standard instead of the formulas in QrCode.cs, so that both would have to be wrong in
/// the same way.
/// </summary>
internal static class QrReader
{
    // ISO/IEC 18004, tables C.1 (level M, masks 0 to 7), D.1 (versions 7 to 10), E.1 and 9.
    private static readonly string[] Formats =
    [
        "101010000010010", "101000100100101", "101111001111100", "101101101001011",
        "100010111111001", "100000011001110", "100111110010111", "100101010100000"
    ];
    private static readonly string[] Versions =
        ["000111110010010100", "001000010110111100", "001001101010011001", "001010010011010011"];
    private static readonly int[][] Alignment =
        [[], [6, 18], [6, 22], [6, 26], [6, 30], [6, 34], [6, 22, 38], [6, 24, 42], [6, 26, 46], [6, 28, 50]];
    // correction codewords per block, then (number of blocks, data codewords) for each group
    private static readonly int[][] Blocks =
    [
        [10, 1, 16], [16, 1, 28], [26, 1, 44], [18, 2, 32], [24, 2, 43], [16, 4, 27], [18, 4, 31],
        [22, 2, 38, 2, 39], [22, 3, 36, 2, 37], [26, 4, 43, 1, 44]
    ];

    internal static string Read(bool[,] modules)
    {
        int size = modules.GetLength(0), version = (size - 17) / 4;
        bool[,] function = FunctionModules(size, version);
        int mask = ReadFormat(modules, size);
        CheckPatterns(modules, size, version);

        var bits = new List<bool>();
        bool up = true;
        for (int right = size - 1; right > 0; right -= 2, up = !up)
        {
            if (right == 6) right--;
            for (int i = 0; i < size; i++)
                foreach (int column in new[] { right, right - 1 })
                {
                    int row = up ? size - 1 - i : i;
                    if (!function[row, column]) bits.Add(modules[row, column] ^ Masked(mask, row, column));
                }
        }

        byte[] codewords = [.. bits.Chunk(8).Where(part => part.Length == 8)
            .Select(part => (byte)part.Aggregate(0, (value, bit) => value * 2 + (bit ? 1 : 0)))];
        byte[] data = Deinterleave(codewords, Blocks[version - 1]);
        int position = 0;
        int Take(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++, position++) value = value * 2 + (data[position / 8] >> (7 - position % 8) & 1);
            return value;
        }
        if (Take(4) != 4) throw new InvalidDataException("Not byte mode.");
        byte[] text = new byte[Take(version < 10 ? 8 : 16)];
        for (int i = 0; i < text.Length; i++) text[i] = (byte)Take(8);
        return Encoding.UTF8.GetString(text);
    }

    private static bool[,] FunctionModules(int size, int version)
    {
        var function = new bool[size, size];
        void Fill(int row, int column, int height, int width)
        {
            for (int y = row; y < row + height; y++)
                for (int x = column; x < column + width; x++) function[y, x] = true;
        }
        Fill(0, 0, 9, 9);
        Fill(0, size - 8, 9, 8);
        Fill(size - 8, 0, 8, 9);
        Fill(6, 0, 1, size);
        Fill(0, 6, size, 1);
        foreach (var (row, column) in AlignmentPatterns(version)) Fill(row - 2, column - 2, 5, 5);
        if (version >= 7) { Fill(size - 11, 0, 3, 6); Fill(0, size - 11, 6, 3); }
        return function;
    }

    private static IEnumerable<(int Row, int Column)> AlignmentPatterns(int version)
    {
        int[] at = Alignment[version - 1];
        return from row in at from column in at
               where !(row == 6 && column == 6) && !(row == 6 && column == at[^1]) && !(row == at[^1] && column == 6)
               select (row, column);
    }

    private static int ReadFormat(bool[,] modules, int size)
    {
        // most significant bit first: around the top left finder, then split over the other two
        (int, int)[] near = [(8, 0), (8, 1), (8, 2), (8, 3), (8, 4), (8, 5), (8, 7), (8, 8), (7, 8), (5, 8), (4, 8), (3, 8), (2, 8), (1, 8), (0, 8)];
        var far = Enumerable.Range(1, 7).Select(i => (size - i, 8)).Concat(Enumerable.Range(0, 8).Select(i => (8, size - 8 + i)));
        string Bits(IEnumerable<(int Row, int Column)> places) => string.Concat(places.Select(place => modules[place.Row, place.Column] ? '1' : '0'));
        string first = Bits(near);
        int mask = Array.IndexOf(Formats, first);
        return mask >= 0 && first == Bits(far) && modules[size - 8, 8]
            ? mask
            : throw new InvalidDataException("Format information is wrong: " + first);
    }

    private static void CheckPatterns(bool[,] modules, int size, int version)
    {
        string[] finder = ["1111111", "1000001", "1011101", "1011101", "1011101", "1000001", "1111111"];
        string[] alignment = ["11111", "10001", "10101", "10001", "11111"];
        void Require(int row, int column, string[] pattern)
        {
            for (int y = 0; y < pattern.Length; y++)
                for (int x = 0; x < pattern.Length; x++)
                    if (modules[row + y, column + x] != (pattern[y][x] == '1')) throw new InvalidDataException($"Pattern at {row},{column} is wrong.");
        }
        Require(0, 0, finder);
        Require(0, size - 7, finder);
        Require(size - 7, 0, finder);
        foreach (var (row, column) in AlignmentPatterns(version)) Require(row - 2, column - 2, alignment);
        for (int i = 0; i < 8; i++)
            if (modules[7, i] || modules[i, 7] || modules[7, size - 1 - i] || modules[i, size - 8] || modules[size - 8, i] || modules[size - 1 - i, 7])
                throw new InvalidDataException("A finder is not separated.");
        for (int i = 8; i < size - 8; i++)
            if (modules[6, i] != (i % 2 == 0) || modules[i, 6] != (i % 2 == 0)) throw new InvalidDataException("The timing line is wrong.");
        if (version < 7) return;
        for (int i = 0; i < 18; i++)
        {
            bool expected = Versions[version - 7][17 - i] == '1';
            if (modules[size - 11 + i % 3, i / 3] != expected || modules[i / 3, size - 11 + i % 3] != expected) throw new InvalidDataException("Version information is wrong.");
        }
    }

    private static bool Masked(int mask, int i, int j) => mask switch
    {
        0 => (i + j) % 2 == 0,
        1 => i % 2 == 0,
        2 => j % 3 == 0,
        3 => (i + j) % 3 == 0,
        4 => (i / 2 + j / 3) % 2 == 0,
        5 => i * j % 2 + i * j % 3 == 0,
        6 => (i * j % 2 + i * j % 3) % 2 == 0,
        _ => (i * j % 3 + (i + j) % 2) % 2 == 0
    };

    private static byte[] Deinterleave(byte[] codewords, int[] table)
    {
        int correction = table[0], next = 0;
        var blocks = new List<byte[]>();
        for (int group = 1; group < table.Length; group += 2)
            for (int i = 0; i < table[group]; i++) blocks.Add(new byte[table[group + 1] + correction]);
        int Data(byte[] block) => block.Length - correction;
        for (int i = 0; i < blocks.Max(Data); i++)
            foreach (byte[] block in blocks.Where(block => i < Data(block))) block[i] = codewords[next++];
        for (int i = 0; i < correction; i++)
            foreach (byte[] block in blocks) block[Data(block) + i] = codewords[next++];
        if (next != codewords.Length) throw new InvalidDataException($"{codewords.Length} codewords, expected {next}.");
        foreach (byte[] block in blocks) CheckCorrection(block, correction);
        return [.. blocks.SelectMany(block => block[..Data(block)])];
    }

    // A block is right when it is zero at every root of the generator polynomial.
    private static void CheckCorrection(byte[] block, int correction)
    {
        var power = new int[255];
        var log = new int[256];
        for (int i = 0, value = 1; i < 255; i++)
        {
            power[i] = value;
            log[value] = i;
            value *= 2;
            if (value > 255) value ^= 285;
        }
        for (int root = 0; root < correction; root++)
        {
            int sum = 0;
            foreach (byte value in block) sum = (sum == 0 ? 0 : power[(log[sum] + root) % 255]) ^ value;
            if (sum != 0) throw new InvalidDataException("Error correction is wrong.");
        }
    }
}
