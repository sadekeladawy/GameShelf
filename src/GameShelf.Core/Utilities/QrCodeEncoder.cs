using System.Text;

namespace GameShelf.Core.Utilities;

public sealed class QrCodeMatrix
{
    public int Version { get; }
    public int Size { get; }
    private readonly bool[,] _modules;

    public QrCodeMatrix(int version, bool[,] modules)
    {
        Version = version;
        _modules = modules;
        Size = modules.GetLength(0);
    }

    public bool Get(int x, int y) => _modules[y, x];
}

/// <summary>
/// Zero-dependency pure C# ISO/IEC 18004 QR Code encoder (Byte mode, Error Correction Level M, Versions 1–9).
/// Supports up to 180 UTF-8 bytes — plenty for local LAN pairing URLs like http://192.168.1.42:47821/?pair=...
/// Produces fully standards-compliant QR codes scannable by iOS Camera and Android Google Lens.
/// </summary>
public static class QrCodeEncoder
{
    // Exact ISO/IEC 18004 Level M parameters for Versions 1..9:
    // (DataCapacityBytes, TotalDataCodewords, EcCodewordsPerBlock, Group1Blocks, Group1DataCw, Group2Blocks, Group2DataCw)
    private static readonly (int MaxBytes, int TotalDataCw, int EcPerBlock, int G1Blocks, int G1Data, int G2Blocks, int G2Data)[] VersionTableM =
    [
        default, // 0 unused
        (14,   16, 10, 1, 16, 0,  0), // V1  (21x21)
        (26,   28, 16, 1, 28, 0,  0), // V2  (25x25)
        (42,   44, 26, 1, 44, 0,  0), // V3  (29x29)
        (62,   64, 18, 2, 32, 0,  0), // V4  (33x33)
        (84,   86, 24, 2, 43, 0,  0), // V5  (37x37)
        (106, 108, 16, 4, 27, 0,  0), // V6  (41x41)
        (122, 124, 18, 4, 31, 0,  0), // V7  (45x45)
        (152, 154, 22, 2, 38, 2, 39), // V8  (49x49)
        (180, 182, 22, 3, 36, 2, 37)  // V9  (53x53)
    ];

    private static readonly int[][] AlignmentCenters =
    [
        [],
        [],
        [6, 18],
        [6, 22],
        [6, 26],
        [6, 30],
        [6, 34],
        [6, 22, 38],
        [6, 24, 42],
        [6, 26, 46]
    ];

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrCodeEncoder()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++)
        {
            GfExp[i] = GfExp[i - 255];
        }
    }

    public static QrCodeMatrix Encode(string text)
    {
        var payload = Encoding.UTF8.GetBytes(text ?? string.Empty);

        int version = -1;
        for (int v = 1; v < VersionTableM.Length; v++)
        {
            if (payload.Length <= VersionTableM[v].MaxBytes)
            {
                version = v;
                break;
            }
        }
        if (version < 0)
        {
            throw new ArgumentException($"QR payload ({payload.Length} bytes) exceeds Version 9 Level M capacity (180 bytes).", nameof(text));
        }

        var spec = VersionTableM[version];
        var dataCodewords = BuildDataCodewords(payload, spec.TotalDataCw);
        var finalStream = BuildInterleavedCodewords(dataCodewords, spec);

        int size = 17 + (version * 4);
        var baseModules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(version, size, baseModules, isFunction);
        PlaceCodewordBits(size, baseModules, isFunction, finalStream);

        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        bool[,] bestGrid = baseModules;

        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])baseModules.Clone();
            ApplyMask(size, candidate, isFunction, mask);
            DrawFormatBits(size, candidate, mask);
            int penalty = ComputePenaltyScore(size, candidate);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestGrid = candidate;
            }
        }

        // Also stamp version info for V7..V9 (required by ISO/IEC 18004 for version >= 7)
        if (version >= 7)
        {
            DrawVersionInfo(version, size, bestGrid);
        }

        _ = bestMask;
        return new QrCodeMatrix(version, bestGrid);
    }

    private static byte[] BuildDataCodewords(byte[] payload, int totalDataCw)
    {
        var bits = new List<bool>(totalDataCw * 8);

        void AppendBits(int value, int bitCount)
        {
            for (int i = bitCount - 1; i >= 0; i--)
            {
                bits.Add(((value >> i) & 1) != 0);
            }
        }

        // Byte mode indicator (0100) + 8-bit length (valid for versions 1..9)
        AppendBits(0b0100, 4);
        AppendBits(payload.Length, 8);
        foreach (byte b in payload)
        {
            AppendBits(b, 8);
        }

        int totalBits = totalDataCw * 8;
        int terminatorLen = Math.Min(4, totalBits - bits.Count);
        AppendBits(0, terminatorLen);

        while (bits.Count % 8 != 0)
        {
            bits.Add(false);
        }

        var codewords = new byte[totalDataCw];
        int cwIdx = 0;
        for (int i = 0; i < bits.Count && cwIdx < totalDataCw; i += 8)
        {
            int val = 0;
            for (int b = 0; b < 8; b++)
            {
                val = (val << 1) | (bits[i + b] ? 1 : 0);
            }
            codewords[cwIdx++] = (byte)val;
        }

        byte[] padBytes = [0xEC, 0x11];
        int padIdx = 0;
        while (cwIdx < totalDataCw)
        {
            codewords[cwIdx++] = padBytes[padIdx];
            padIdx ^= 1;
        }

        return codewords;
    }

    private static byte[] BuildInterleavedCodewords(
        byte[] dataCodewords,
        (int MaxBytes, int TotalDataCw, int EcPerBlock, int G1Blocks, int G1Data, int G2Blocks, int G2Data) spec)
    {
        var dataBlocks = new List<byte[]>();
        var ecBlocks = new List<byte[]>();
        var genPoly = BuildReedSolomonGenerator(spec.EcPerBlock);

        int offset = 0;
        for (int i = 0; i < spec.G1Blocks; i++)
        {
            var block = new byte[spec.G1Data];
            Array.Copy(dataCodewords, offset, block, 0, spec.G1Data);
            offset += spec.G1Data;
            dataBlocks.Add(block);
            ecBlocks.Add(ComputeReedSolomonEc(block, genPoly));
        }

        for (int i = 0; i < spec.G2Blocks; i++)
        {
            var block = new byte[spec.G2Data];
            Array.Copy(dataCodewords, offset, block, 0, spec.G2Data);
            offset += spec.G2Data;
            dataBlocks.Add(block);
            ecBlocks.Add(ComputeReedSolomonEc(block, genPoly));
        }

        int maxDataLen = Math.Max(spec.G1Data, spec.G2Data);
        var result = new List<byte>(spec.TotalDataCw + (dataBlocks.Count * spec.EcPerBlock));

        for (int col = 0; col < maxDataLen; col++)
        {
            foreach (var b in dataBlocks)
            {
                if (col < b.Length) result.Add(b[col]);
            }
        }

        for (int col = 0; col < spec.EcPerBlock; col++)
        {
            foreach (var ec in ecBlocks)
            {
                result.Add(ec[col]);
            }
        }

        return result.ToArray();
    }

    private static byte[] BuildReedSolomonGenerator(int degree)
    {
        var poly = new byte[degree + 1];
        poly[degree] = 1;
        for (int i = 0; i < degree; i++)
        {
            byte root = GfExp[i];
            for (int j = 0; j < degree; j++)
            {
                poly[j] = (byte)(GfMultiply(poly[j], root) ^ poly[j + 1]);
            }
            poly[degree] = GfMultiply(poly[degree], root);
        }
        return poly;
    }

    private static byte[] ComputeReedSolomonEc(byte[] data, byte[] genPoly)
    {
        int ecLen = genPoly.Length - 1;
        var rem = new byte[ecLen];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, ecLen - 1);
            rem[ecLen - 1] = 0;
            for (int j = 0; j < ecLen; j++)
            {
                rem[j] ^= GfMultiply(genPoly[j + 1], factor);
            }
        }
        return rem;
    }

    private static byte GfMultiply(byte a, byte b)
    {
        if (a == 0 || b == 0) return 0;
        return GfExp[GfLog[a] + GfLog[b]];
    }

    private static void DrawFunctionPatterns(int version, int size, bool[,] modules, bool[,] isFunction)
    {
        void SetFunc(int x, int y, bool dark)
        {
            if (x < 0 || y < 0 || x >= size || y >= size) return;
            modules[y, x] = dark;
            isFunction[y, x] = true;
        }

        // Timing patterns
        for (int i = 0; i < size; i++)
        {
            SetFunc(6, i, i % 2 == 0);
            SetFunc(i, 6, i % 2 == 0);
        }

        // 3 Finder patterns + 1-module white separators
        void DrawFinder(int cx, int cy)
        {
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunc(cx + dx, cy + dy, dist != 2 && dist != 4);
                }
            }
        }

        DrawFinder(3, 3);
        DrawFinder(size - 4, 3);
        DrawFinder(3, size - 4);

        // Alignment patterns (V2..V9)
        var centers = AlignmentCenters[version];
        for (int i = 0; i < centers.Length; i++)
        {
            for (int j = 0; j < centers.Length; j++)
            {
                // Skip corners overlapping the 3 finder patterns
                if ((i == 0 && j == 0) ||
                    (i == 0 && j == centers.Length - 1) ||
                    (i == centers.Length - 1 && j == 0))
                {
                    continue;
                }

                int cx = centers[i];
                int cy = centers[j];
                for (int dy = -2; dy <= 2; dy++)
                {
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        SetFunc(cx + dx, cy + dy, dist != 1);
                    }
                }
            }
        }

        // Reserve Format Information modules
        for (int i = 0; i <= 8; i++)
        {
            if (i != 6)
            {
                isFunction[8, i] = true;
                isFunction[i, 8] = true;
            }
        }
        for (int i = 0; i < 8; i++)
        {
            isFunction[8, size - 1 - i] = true;
        }
        for (int i = 0; i < 7; i++)
        {
            isFunction[size - 1 - i, 8] = true;
        }

        // Fixed Dark Module at (8, 4*version + 9)
        SetFunc(8, size - 8, true);

        // Reserve Version Information blocks for V7..V9
        if (version >= 7)
        {
            for (int i = 0; i < 6; i++)
            {
                for (int j = 0; j < 3; j++)
                {
                    isFunction[size - 11 + j, i] = true;
                    isFunction[i, size - 11 + j] = true;
                }
            }
        }
    }

    private static void PlaceCodewordBits(int size, bool[,] modules, bool[,] isFunction, byte[] data)
    {
        int bitIdx = 0;
        int totalBits = data.Length * 8;
        bool upward = true;

        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5; // Skip vertical timing column
            for (int vert = 0; vert < size; vert++)
            {
                int y = upward ? (size - 1 - vert) : vert;
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    if (isFunction[y, x]) continue;

                    bool dark = false;
                    if (bitIdx < totalBits)
                    {
                        dark = ((data[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    modules[y, x] = dark;
                }
            }
            upward = !upward;
        }
    }

    private static void ApplyMask(int size, bool[,] modules, bool[,] isFunction, int mask)
    {
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (isFunction[y, x]) continue;
                bool invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => ((y / 2) + (x / 3)) % 2 == 0,
                    5 => ((x * y) % 2) + ((x * y) % 3) == 0,
                    6 => (((x * y) % 2) + ((x * y) % 3)) % 2 == 0,
                    7 => (((x + y) % 2) + ((x * y) % 3)) % 2 == 0,
                    _ => false
                };
                if (invert) modules[y, x] = !modules[y, x];
            }
        }
    }

    private static void DrawFormatBits(int size, bool[,] modules, int mask)
    {
        // Level M indicator = 00 (binary)
        int data = (0b00 << 3) | (mask & 0b111);
        int rem = data;
        for (int i = 0; i < 10; i++)
        {
            rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        }
        int bits = ((data << 10) | rem) ^ 0x5412;

        // First copy around top-left finder
        for (int i = 0; i <= 5; i++) modules[i, 8] = ((bits >> i) & 1) != 0;
        modules[7, 8] = ((bits >> 6) & 1) != 0;
        modules[8, 8] = ((bits >> 7) & 1) != 0;
        modules[8, 7] = ((bits >> 8) & 1) != 0;
        for (int i = 9; i < 15; i++) modules[8, 14 - i] = ((bits >> i) & 1) != 0;

        // Second copy split across top-right and bottom-left
        for (int i = 0; i < 8; i++) modules[8, size - 1 - i] = ((bits >> i) & 1) != 0;
        for (int i = 8; i < 15; i++) modules[size - 15 + i, 8] = ((bits >> i) & 1) != 0;
        modules[size - 8, 8] = true; // Fixed dark module
    }

    private static void DrawVersionInfo(int version, int size, bool[,] modules)
    {
        int rem = version;
        for (int i = 0; i < 12; i++)
        {
            rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
        }
        int bits = (version << 12) | rem;

        for (int i = 0; i < 18; i++)
        {
            bool dark = ((bits >> i) & 1) != 0;
            int a = size - 11 + (i % 3);
            int b = i / 3;
            modules[a, b] = dark;
            modules[b, a] = dark;
        }
    }

    private static int ComputePenaltyScore(int size, bool[,] m)
    {
        int penalty = 0;

        // Rule 1: 5+ consecutive same-color modules in rows & columns
        for (int y = 0; y < size; y++)
        {
            int runRow = 1;
            int runCol = 1;
            for (int x = 1; x < size; x++)
            {
                if (m[y, x] == m[y, x - 1]) runRow++;
                else
                {
                    if (runRow >= 5) penalty += 3 + (runRow - 5);
                    runRow = 1;
                }

                if (m[x, y] == m[x - 1, y]) runCol++;
                else
                {
                    if (runCol >= 5) penalty += 3 + (runCol - 5);
                    runCol = 1;
                }
            }
            if (runRow >= 5) penalty += 3 + (runRow - 5);
            if (runCol >= 5) penalty += 3 + (runCol - 5);
        }

        // Rule 2: 2x2 blocks
        for (int y = 0; y < size - 1; y++)
        {
            for (int x = 0; x < size - 1; x++)
            {
                bool c = m[y, x];
                if (c == m[y, x + 1] && c == m[y + 1, x] && c == m[y + 1, x + 1])
                {
                    penalty += 3;
                }
            }
        }

        // Rule 4: balance of dark modules
        int darkCount = 0;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (m[y, x]) darkCount++;
            }
        }
        int total = size * size;
        int k = Math.Abs((darkCount * 20) - (total * 10)) / total;
        penalty += k * 10;

        return penalty;
    }
}
