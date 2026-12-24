// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

namespace Bitgem.Wallet;

/// <summary>
/// QR code (ISO 18004) for one address: always version 6 (41 x 41), in bytes, so the scanned text is
/// exactly the address as copied (capital and small letters kept; other apps refuse "GEM1..." or
/// "BC1..." and base58 addresses of Solana and Tron change meaning in capitals). Level H when the text
/// fits (up to 58 characters), else level Q (up to 74). Both stay readable with the logo in the middle.
/// </summary>
public static class QrCode
{
    public const int Size = 41, MaxBytes = 74;
    private const int Blocks = 4, HighBytes = 58;

    /// <summary>Level H (15 data and 28 check words per block) or Q (19 and 24).</summary>
    private static (int Data, int Ec, int Format) Level(int length) => length <= HighBytes ? (15, 28, 2) : (19, 24, 3);

    /// <summary>True is a dark module. Index is [y, x].</summary>
    public static bool[,] Encode(string text)
    {
        if (text.Length > MaxBytes || text.Any(c => c is < ' ' or > '~')) throw new ArgumentException("Cannot be a QR code of this kind");
        var level = Level(text.Length);
        var words = Interleave(DataWords(text, level.Data), level.Data, level.Ec);
        bool[,]? best = null;
        var bestPenalty = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            var m = Draw(words, mask, level.Format);
            var p = Penalty(m);
            if (p < bestPenalty) (best, bestPenalty) = (m, p);
        }
        return best!;
    }

    private static byte[] DataWords(string text, int dataPerBlock)
    {
        var bits = new List<bool>();
        void Put(int v, int n) { for (int i = n - 1; i >= 0; i--) bits.Add((v >> i & 1) != 0); }
        Put(4, 4);
        Put(text.Length, 8);
        foreach (var c in text) Put(c, 8);
        int total = Blocks * dataPerBlock * 8;
        Put(0, Math.Min(4, total - bits.Count));
        while (bits.Count % 8 != 0) bits.Add(false);
        for (int pad = 0xec; bits.Count < total; pad ^= 0xec ^ 0x11) Put(pad, 8);
        return [.. bits.Chunk(8).Select(b => (byte)b.Aggregate(0, (a, x) => a << 1 | (x ? 1 : 0)))];
    }

    private static byte[] Interleave(byte[] data, int dataPerBlock, int ecPerBlock)
    {
        var blocks = data.Chunk(dataPerBlock).ToArray();
        var ec = blocks.Select(b => ReedSolomon(b, ecPerBlock)).ToArray();
        var r = new List<byte>();
        for (int i = 0; i < dataPerBlock; i++) foreach (var b in blocks) r.Add(b[i]);
        for (int i = 0; i < ecPerBlock; i++) foreach (var b in ec) r.Add(b[i]);
        return [.. r];
    }

    private static byte Mul(byte a, byte b)
    {
        int r = 0;
        for (int i = 7; i >= 0; i--) { r = r << 1 ^ (r >> 7) * 0x11d; r ^= (b >> i & 1) * a; }
        return (byte)r;
    }

    private static byte[] ReedSolomon(byte[] data, int ecPerBlock)
    {
        var gen = new byte[ecPerBlock];
        gen[^1] = 1;
        byte root = 1;
        for (int i = 0; i < ecPerBlock; i++, root = Mul(root, 2))
            for (int j = 0; j < ecPerBlock; j++) { gen[j] = Mul(gen[j], root); if (j + 1 < ecPerBlock) gen[j] ^= gen[j + 1]; }
        var rem = new byte[ecPerBlock];
        foreach (var d in data)
        {
            var f = (byte)(d ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, ecPerBlock - 1);
            rem[^1] = 0;
            for (int i = 0; i < ecPerBlock; i++) rem[i] ^= Mul(gen[i], f);
        }
        return rem;
    }

    private static bool[,] Draw(byte[] words, int mask, int level)
    {
        var m = new bool[Size, Size];
        var used = new bool[Size, Size];
        void Set(int x, int y, bool dark) { if (x is >= 0 and < Size && y is >= 0 and < Size) { m[y, x] = dark; used[y, x] = true; } }
        for (int i = 0; i < Size; i++) { Set(6, i, i % 2 == 0); Set(i, 6, i % 2 == 0); }
        foreach (var (cx, cy) in new[] { (3, 3), (Size - 4, 3), (3, Size - 4) })
            for (int dy = -4; dy <= 4; dy++) for (int dx = -4; dx <= 4; dx++) { var d = Math.Max(Math.Abs(dx), Math.Abs(dy)); Set(cx + dx, cy + dy, d != 2 && d != 4); }
        for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++) Set(34 + dx, 34 + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
        // Format: level (H = binary 10, Q = 11) and the mask, with its BCH code.
        int f = level << 3 | mask, rem = f;
        for (int i = 0; i < 10; i++) rem = rem << 1 ^ (rem >> 9) * 0x537;
        int bits = (f << 10 | rem) ^ 0x5412;
        bool B(int i) => (bits >> i & 1) != 0;
        for (int i = 0; i <= 5; i++) Set(8, i, B(i));
        Set(8, 7, B(6)); Set(8, 8, B(7)); Set(7, 8, B(8));
        for (int i = 9; i < 15; i++) Set(14 - i, 8, B(i));
        for (int i = 0; i < 8; i++) Set(Size - 1 - i, 8, B(i));
        for (int i = 8; i < 15; i++) Set(8, Size - 15 + i, B(i));
        Set(8, Size - 8, true);
        int n = 0;
        for (int right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int v = 0; v < Size; v++)
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j, y = (right + 1 & 2) == 0 ? Size - 1 - v : v;
                    if (used[y, x]) continue;
                    var dark = n < words.Length * 8 && (words[n >> 3] >> (7 - (n & 7)) & 1) != 0;
                    n++;
                    m[y, x] = dark ^ mask switch
                    {
                        0 => (x + y) % 2 == 0, 1 => y % 2 == 0, 2 => x % 3 == 0, 3 => (x + y) % 3 == 0,
                        4 => (x / 3 + y / 2) % 2 == 0, 5 => x * y % 2 + x * y % 3 == 0, 6 => (x * y % 2 + x * y % 3) % 2 == 0, _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                    };
                }
        }
        return m;
    }

    private static int Penalty(bool[,] m)
    {
        int p = 0, dark = 0;
        for (int turn = 0; turn < 2; turn++)
            for (int a = 0; a < Size; a++)
            {
                bool At(int b) => turn == 0 ? m[a, b] : m[b, a];
                for (int b = 0, run = 0; b < Size; b++)
                {
                    run = b > 0 && At(b) == At(b - 1) ? run + 1 : 1;
                    if (run == 5) p += 3; else if (run > 5) p++;
                }
                for (int b = 0; b + 11 <= Size; b++)
                {
                    int v = 0;
                    for (int k = 0; k < 11; k++) v = v << 1 | (At(b + k) ? 1 : 0);
                    if (v is 0b10111010000 or 0b00001011101) p += 40;
                }
            }
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                if (m[y, x]) dark++;
                if (x > 0 && y > 0 && m[y, x] == m[y - 1, x] && m[y, x] == m[y, x - 1] && m[y, x] == m[y - 1, x - 1]) p += 3;
            }
        return p + Math.Abs(dark * 20 - Size * Size * 10) / (Size * Size) * 10;
    }
}
