using System.Numerics;
using System.Runtime.InteropServices;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// A baseline JPEG encoder (JFIF, 8-bit YCbCr 4:4:4, the ITU T.81 Annex K example tables scaled by quality, standard
/// Huffman tables). Managed code only, so capture stays Native AOT safe with no image library. Used to fit the image
/// budget when PNG is too large (spec capture.rules).
/// </summary>
internal static class Jpeg
{
    private static readonly byte[] Zigzag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    private static readonly byte[] LumaQ =
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    ];

    private static readonly byte[] ChromaQ =
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    ];

    // Standard Huffman tables (T.81 K.3): code counts per length 1..16, then the values.
    private static readonly byte[] DcLumaBits = [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] DcLumaVals = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static readonly byte[] DcChromaBits = [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
    private static readonly byte[] DcChromaVals = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static readonly byte[] AcLumaBits = [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d];
    private static readonly byte[] AcLumaVals =
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08,
        0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
        0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6,
        0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
        0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa,
    ];
    private static readonly byte[] AcChromaBits = [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77];
    private static readonly byte[] AcChromaVals =
    [
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
        0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0, 0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34, 0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
        0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
        0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4,
        0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
        0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa,
    ];

    private readonly record struct Code(ushort Bits, byte Length);

    private static Code[] Table(byte[] counts, byte[] values)
    {
        var table = new Code[256];
        int code = 0, k = 0;
        for (var len = 1; len <= 16; len++)
        {
            for (var i = 0; i < counts[len - 1]; i++) table[values[k++]] = new Code((ushort)code++, (byte)len);
            code <<= 1;
        }
        return table;
    }

    private static readonly Code[] DcLuma = Table(DcLumaBits, DcLumaVals), DcChroma = Table(DcChromaBits, DcChromaVals),
        AcLuma = Table(AcLumaBits, AcLumaVals), AcChroma = Table(AcChromaBits, AcChromaVals);

    private static byte[] Scale(byte[] baseTable, int quality)
    {
        quality = Math.Clamp(quality, 1, 100);
        var s = quality < 50 ? 5000 / quality : 200 - quality * 2;
        var q = new byte[64];
        for (var i = 0; i < 64; i++) q[i] = (byte)Math.Clamp((baseTable[i] * s + 50) / 100, 1, 255);
        return q;
    }

    public static byte[] Encode(RawFrame f, int quality)
    {
        ArgumentNullException.ThrowIfNull(f);
        var lq = Scale(LumaQ, quality);
        var cq = Scale(ChromaQ, quality);
        using var o = new MemoryStream();
        void W(params byte[] b) => o.Write(b);
        void W16(int v) => W((byte)(v >> 8), (byte)v);
        W(0xFF, 0xD8);                                                              // SOI
        W(0xFF, 0xE0); W16(16); W((byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0); W16(1); W16(1); W(0, 0); // APP0 JFIF
        foreach (var (id, q) in new[] { ((byte)0, lq), ((byte)1, cq) })            // DQT, zigzag order
        {
            W(0xFF, 0xDB); W16(67); W(id);
            for (var i = 0; i < 64; i++) W(q[Zigzag[i]]);
        }
        W(0xFF, 0xC0); W16(17); W(8); W16(f.Height); W16(f.Width); W(3);            // SOF0, 4:4:4
        W(1, 0x11, 0); W(2, 0x11, 1); W(3, 0x11, 1);
        foreach (var (cls, id, bits, vals) in new[] { (0, 0, DcLumaBits, DcLumaVals), (1, 0, AcLumaBits, AcLumaVals), (0, 1, DcChromaBits, DcChromaVals), (1, 1, AcChromaBits, AcChromaVals) })
        {
            W(0xFF, 0xC4); W16(3 + 16 + vals.Length); W((byte)((cls << 4) | id)); o.Write(bits); o.Write(vals); // DHT
        }
        W(0xFF, 0xDA); W16(12); W(3); W(1, 0x00); W(2, 0x11); W(3, 0x11); W(0, 63, 0); // SOS

        var bw = new BitWriter(o);
        int dcY = 0, dcCb = 0, dcCr = 0;
        var y = new float[64]; var cb = new float[64]; var cr = new float[64];
        for (var by = 0; by < f.Height; by += 8)
            for (var bx = 0; bx < f.Width; bx += 8)
            {
                for (var j = 0; j < 8; j++)
                    for (var i = 0; i < 8; i++)
                    {
                        var px = Math.Min(bx + i, f.Width - 1);
                        var py = Math.Min(by + j, f.Height - 1);
                        var k = (py * f.Width + px) * 4;
                        float b = f.Bgra[k], g = f.Bgra[k + 1], r = f.Bgra[k + 2];
                        y[j * 8 + i] = 0.299f * r + 0.587f * g + 0.114f * b - 128;
                        cb[j * 8 + i] = -0.168736f * r - 0.331264f * g + 0.5f * b;
                        cr[j * 8 + i] = 0.5f * r - 0.418688f * g - 0.081312f * b;
                    }
                dcY = Block(bw, y, lq, dcY, DcLuma, AcLuma);
                dcCb = Block(bw, cb, cq, dcCb, DcChroma, AcChroma);
                dcCr = Block(bw, cr, cq, dcCr, DcChroma, AcChroma);
            }
        bw.Flush();
        W(0xFF, 0xD9);                                                              // EOI
        return o.ToArray();
    }

    /// <summary>The 8-point cosine transform, a row a sample and a column a frequency, and the same turned over.</summary>
    private static readonly float[] Cos = Enumerable.Range(0, 64).Select(n => (float)(Math.Cos((2 * (n / 8) + 1) * (n % 8) * Math.PI / 16) * (n % 8 == 0 ? Math.Sqrt(0.125) : 0.5))).ToArray(),
        CosTurned = Enumerable.Range(0, 64).Select(n => Cos[n % 8 * 8 + n / 8]).ToArray();

    /// <summary>The product of two 8x8 matrices.</summary>
    private static void Multiply(ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<float> product)
    {
        var r = MemoryMarshal.Cast<float, Vector4>(right);
        var p = MemoryMarshal.Cast<float, Vector4>(product);
        for (var row = 0; row < 8; row++)
        {
            Vector4 a = default, b = default;
            for (var k = 0; k < 8; k++)
            {
                a += r[k * 2] * left[row * 8 + k];
                b += r[k * 2 + 1] * left[row * 8 + k];
            }
            (p[row * 2], p[row * 2 + 1]) = (a, b);
        }
    }

    private static int Block(BitWriter bw, float[] px, byte[] q, int prevDc, Code[] dc, Code[] ac)
    {
        Span<int> zz = stackalloc int[64];
        Span<float> half = stackalloc float[64], coeff = stackalloc float[64];
        Multiply(CosTurned, px, half);
        Multiply(half, Cos, coeff);
        for (var i = 0; i < 64; i++) zz[i] = (int)MathF.Round(coeff[Zigzag[i]] / q[Zigzag[i]]);
        var diff = zz[0] - prevDc;
        Emit(bw, dc, diff, 0);
        var run = 0;
        for (var i = 1; i < 64; i++)
        {
            if (zz[i] == 0) { run++; continue; }
            while (run > 15) { bw.Write(ac[0xF0]); run -= 16; }
            Emit(bw, ac, zz[i], run);
            run = 0;
        }
        if (run > 0) bw.Write(ac[0x00]); // EOB
        return zz[0];
    }

    private static void Emit(BitWriter bw, Code[] table, int value, int run)
    {
        var a = Math.Abs(value);
        var size = 0;
        while (a > 0) { size++; a >>= 1; }
        bw.Write(table[(run << 4) | size]);
        if (size > 0) bw.Write(new Code((ushort)(value < 0 ? value + (1 << size) - 1 : value), (byte)size));
    }

    private sealed class BitWriter(Stream s)
    {
        private int _buffer, _count;

        public void Write(Code c)
        {
            if (c.Length == 0) throw new InvalidOperationException("no Huffman code for this symbol");
            _buffer = (_buffer << c.Length) | c.Bits; // at most 7 bits are waiting, and a code has at most 16
            for (_count += c.Length; _count >= 8; _count -= 8)
            {
                var b = (byte)(_buffer >> (_count - 8));
                s.WriteByte(b);
                if (b == 0xFF) s.WriteByte(0); // byte stuffing
            }
        }

        /// <summary>Fills the last byte with ones.</summary>
        public void Flush() => Write(new Code(0x7F, 7));
    }
}
