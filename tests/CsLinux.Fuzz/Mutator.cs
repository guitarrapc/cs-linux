using System.Text;

namespace CsLinux.Fuzz;

/// <summary>Byte-level mutations, AFL-style, plus numbers in text (JSON headers, tar's octal fields).</summary>
internal static class Mutator
{
    private static readonly byte[] InterestingBytes = [0, 1, 0x7f, 0x80, 0xff, (byte)'/', (byte)'.', (byte)'0', (byte)'7', (byte)'"', (byte)'\\', (byte)'{', (byte)'}'];
    private static readonly ulong[] InterestingInts =
    [
        0, 1, 2, 7, 8, 12, 16, 32, 44, 64, 100, 127, 128, 255, 256, 511, 512, 1000, 1023, 1024, 4095, 4096, 4097, 0x7fff, 0x8000, 0xffff, 0x10000,
        0x7fffffff, 0x80000000, 0xfffffffe, 0xffffffff, 0x100000000, 0x7fffffffffffffff, 0x8000000000000000, 0xffffffffffffffff, 1 << 20, 1 << 30,
    ];
    private static readonly string[] InterestingNumbers =
    [
        "0", "-1", "1", "-2147483648", "2147483647", "2147483648", "4294967295", "4294967296", "9223372036854775807", "-9223372036854775808",
        "18446744073709551615", "18446744073709551616", "1e309", "0.5", "65536", "4096", "77777777777", "99999999999", "00000000000", "null", "true", "\"\"",
    ];

    public static byte[] Mutate(Rng r, byte[] input, IReadOnlyList<byte[]> corpus)
    {
        var b = new List<byte>(input);
        int ops = 1 + r.Below(r.Chance(4) ? 16 : 4);
        for (int i = 0; i < ops; i++) Once(r, b, corpus);
        // Bounded: a mutation never grows the input past a few MiB.
        if (b.Count > 8 << 20) b.RemoveRange(8 << 20, b.Count - (8 << 20));
        return [.. b];
    }

    private static void Once(Rng r, List<byte> b, IReadOnlyList<byte[]> corpus)
    {
        int At(int extra = 0) => b.Count + extra <= 0 ? 0 : r.Below(b.Count + extra);
        switch (r.Below(14))
        {
            case 0 when b.Count > 0:
                b[At()] ^= (byte)(1 << r.Below(8));
                break;
            case 1 when b.Count > 0:
                b[At()] = (byte)r.Next();
                break;
            case 2 when b.Count > 0:
                b[At()] = InterestingBytes[r.Below(InterestingBytes.Length)];
                break;
            case 3 when b.Count >= 8:
            {
                // An integer of 2, 4 or 8 bytes, either byte order.
                int width = 2 << r.Below(3);
                if (b.Count < width) break;
                int at = r.Below(b.Count - width + 1);
                ulong v = InterestingInts[r.Below(InterestingInts.Length)];
                if (r.Chance(4)) v = unchecked(v + (ulong)(r.Below(5) - 2));
                bool big = r.Chance(4);
                for (int k = 0; k < width; k++)
                    b[at + (big ? width - 1 - k : k)] = (byte)(v >> (8 * k));
                break;
            }
            case 4 when b.Count > 0:
            {
                int at = At();
                b[at] = (byte)(b[at] + r.Below(70) - 35);
                break;
            }
            case 5 when b.Count > 1:
            {
                int at = At(), n = 1 + r.Below(Math.Min(b.Count - at, r.Chance(3) ? 4096 : 16));
                b.RemoveRange(at, Math.Min(n, b.Count - at));
                break;
            }
            case 6:
            {
                int n = 1 + r.Below(r.Chance(3) ? 1024 : 16);
                var ins = new byte[n];
                byte fill = (byte)r.Next();
                for (int k = 0; k < n; k++) ins[k] = r.Chance(2) ? fill : (byte)r.Next();
                b.InsertRange(At(1), ins);
                break;
            }
            case 7 when b.Count > 1:
            {
                // A piece of the input again (a record, a tar block).
                int from = At(), n = 1 + r.Below(Math.Min(b.Count - from, 1024));
                var piece = b.GetRange(from, n);
                b.InsertRange(At(1), piece);
                break;
            }
            case 8 when b.Count > 1:
            {
                int cut = At();
                b.RemoveRange(cut, b.Count - cut);
                break;
            }
            case 9 when corpus.Count > 1 && b.Count > 0:
            {
                // The start of this input and the rest of another.
                var other = corpus[r.Below(corpus.Count)];
                if (other.Length == 0) break;
                int cut = At(), from = r.Below(other.Length);
                b.RemoveRange(cut, b.Count - cut);
                b.AddRange(other.AsSpan(from).ToArray());
                break;
            }
            case 10 or 11:
                Number(r, b);
                break;
            case 12 when b.Count > 1:
            {
                // Overwrite with another place of the input (keeps the length).
                int from = At(), to = At(), n = 1 + r.Below(Math.Min(64, b.Count - Math.Max(from, to)));
                var piece = b.GetRange(from, Math.Min(n, b.Count - from));
                for (int k = 0; k < piece.Count && to + k < b.Count; k++) b[to + k] = piece[k];
                break;
            }
            case 13 when b.Count > 0:
            {
                // A run of the same byte, as zeroed or filled blocks.
                int at = At(), n = Math.Min(b.Count - at, 1 + r.Below(512));
                byte v = r.Chance(2) ? (byte)0 : (byte)0xff;
                for (int k = 0; k < n; k++) b[at + k] = v;
                break;
            }
        }
    }

    /// <summary>Replaces a run of digits (a JSON number, a tar octal field) with a number at an edge.</summary>
    private static void Number(Rng r, List<byte> b)
    {
        if (b.Count == 0) return;
        int start = r.Below(b.Count);
        int at = -1;
        for (int k = 0; k < b.Count; k++)
        {
            int i = (start + k) % b.Count;
            if (b[i] is >= (byte)'0' and <= (byte)'9') { at = i; break; }
        }
        if (at < 0) return;
        while (at > 0 && b[at - 1] is >= (byte)'0' and <= (byte)'9') at--;
        int end = at;
        while (end < b.Count && b[end] is >= (byte)'0' and <= (byte)'9') end++;
        var text = Encoding.ASCII.GetBytes(InterestingNumbers[r.Below(InterestingNumbers.Length)]);
        // Same width when it fits, as a tar header's fields are.
        if (r.Chance(2) && text.Length <= end - at)
        {
            for (int k = 0; k < end - at; k++) b[at + k] = k < end - at - text.Length ? (byte)'0' : text[k - (end - at - text.Length)];
            return;
        }
        b.RemoveRange(at, end - at);
        b.InsertRange(at, text);
    }
}
