using ToneSnip.Core.Color;
using ToneSnip.Core.Geometry;
using ToneSnip.Core.Hdr;
using ToneSnip.Core.Imaging;
using Xunit;

namespace ToneSnip.Core.Tests;

/// <summary>The private blocks, SDR and HDR, against the copies of their colour maths they shared out.</summary>
public class RedactionMathTests
{
    private static uint Hash(uint seed, uint x, uint y)
    {
        uint h = seed ^ (x * 0x9E3779B1u) ^ (y * 0x85EBCA77u);
        h ^= h >> 16; h *= 0x7FEB352Du; h ^= h >> 15; h *= 0x846CA68Bu; h ^= h >> 16;
        return h;
    }

    private static int GridStart(int edge, int origin, int block)
    {
        int d = edge - origin;
        int cells = d >= 0 ? d / block : -((-d + block - 1) / block);
        return origin + cells * block;
    }

    private static (float H, float S, float V) ToHsv8(byte r8, byte g8, byte b8)
    {
        float r = r8 / 255f, g = g8 / 255f, b = b8 / 255f, max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        float h = d == 0 ? 0 : max == r ? 60 * (((g - b) / d) % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        return ((h + 360) % 360, max == 0 ? 0 : d / max, max);
    }

    private static (byte R, byte G, byte B) FromHsv8(float h, float s, float v)
    {
        float c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        (float r, float g, float b) = h switch { < 60 => (c, x, 0f), < 120 => (x, c, 0f), < 180 => (0f, c, x), < 240 => (0f, x, c), < 300 => (x, 0f, c), _ => (c, 0f, x) };
        return ((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    private static (float H, float S, float V) ToHsvF(float r, float g, float b)
    {
        float max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        float h = d <= 0 ? 0 : max == r ? 60 * (((g - b) / d) % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        return ((h + 360) % 360, max <= 0 ? 0 : d / max, max);
    }

    private static (float R, float G, float B) FromHsvF(float h, float s, float v)
    {
        float c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        (float r, float g, float b) = h switch { < 60 => (c, x, 0f), < 120 => (x, c, 0f), < 180 => (0f, c, x), < 240 => (0f, x, c), < 300 => (x, 0f, c), _ => (c, 0f, x) };
        return (r + m, g + m, b + m);
    }

    /// <summary>The SDR private blocks as they were written before the maths was shared.</summary>
    private static void ReferenceSdr(BgraImage src, BgraImage dst, IntRect r, int block, uint seed, (int L, int T) o)
    {
        (byte mb, byte mg, byte mr) = Redaction.Mean(src, r);
        (float hue, float sat, float val) = ToHsv8(mr, mg, mb);
        for (int by = GridStart(r.Top, o.T, block); by < r.Bottom; by += block)
            for (int bx = GridStart(r.Left, o.L, block); bx < r.Right; bx += block)
            {
                uint hsh = Hash(seed, (uint)((by - o.T) / block), (uint)((bx - o.L) / block));
                float jv = ((hsh & 0xFFFF) / 65535f * 2 - 1) * 0.12f, jh = ((hsh >> 16) / 65535f * 2 - 1) * 6f;
                (byte rr, byte g, byte b) = FromHsv8((hue + jh + 360) % 360, sat, Math.Clamp(val * (1 + jv), 0, 1));
                var cell = IntRect.FromLtrb(Math.Max(bx, r.Left), Math.Max(by, r.Top), Math.Min(bx + block, r.Right), Math.Min(by + block, r.Bottom));
                for (int y = cell.Top; y < cell.Bottom; y++) for (int x = cell.Left; x < cell.Right; x++) { int i = (y * dst.Width + x) * 4; dst.Data[i] = b; dst.Data[i + 1] = g; dst.Data[i + 2] = rr; dst.Data[i + 3] = 255; }
            }
    }

    /// <summary>The HDR private blocks as they were written before the maths was shared.</summary>
    private static void ReferenceHdr(HalfImage img, IntRect r, int block, uint seed, (int L, int T) o, float clampWhite)
    {
        (float mr, float mg, float mb) = HdrRedaction.Mean(img, r);
        float peak = Math.Max(mr, Math.Max(mg, mb));
        if (peak > clampWhite) { float k = clampWhite / peak; mr *= k; mg *= k; mb *= k; }
        (float hue, float sat, float val) = ToHsvF(mr, mg, mb);
        for (int by = GridStart(r.Top, o.T, block); by < r.Bottom; by += block)
            for (int bx = GridStart(r.Left, o.L, block); bx < r.Right; bx += block)
            {
                var cell = IntRect.FromLtrb(Math.Max(bx, r.Left), Math.Max(by, r.Top), Math.Min(bx + block, r.Right), Math.Min(by + block, r.Bottom));
                if (cell.IsEmpty) continue;
                uint hsh = Hash(seed, (uint)((by - o.T) / block), (uint)((bx - o.L) / block));
                float jv = ((hsh & 0xFFFF) / 65535f * 2 - 1) * 0.12f, jh = ((hsh >> 16) / 65535f * 2 - 1) * 6f;
                (float cr, float cg, float cb) = FromHsvF((hue + jh + 360) % 360, sat, Math.Max(0f, val * (1 + jv)));
                ushort hr = Transfer.FloatToHalf(cr), hg = Transfer.FloatToHalf(cg), hb = Transfer.FloatToHalf(cb);
                for (int y = cell.Top; y < cell.Bottom; y++) for (int x = cell.Left; x < cell.Right; x++) { int i = (y * img.Width + x) * 4; img.Data[i] = hr; img.Data[i + 1] = hg; img.Data[i + 2] = hb; img.Data[i + 3] = 0x3C00; }
            }
    }

    [Fact]
    public void Private_blocks_are_the_same_as_before_in_both_files()
    {
        var rng = new Random(5);
        for (int t = 0; t < 400; t++)
        {
            int w = rng.Next(1, 60), h = rng.Next(1, 60), block = new[] { 6, 12, 24 }[rng.Next(3)];
            var r = IntRect.FromLtrb(rng.Next(0, w), rng.Next(0, h), w, h);
            (int, int) origin = (r.Left - rng.Next(0, 30), r.Top - rng.Next(0, 30));
            uint seed = (uint)rng.Next();

            // A flat colour now and then, so grey (no hue) and black means are covered as well as mixed ones.
            var src = new BgraImage(w, h, new byte[w * h * 4]);
            if (t % 4 == 0) { byte v = (byte)rng.Next(256); src.Data.AsSpan().Fill(v); }
            else rng.NextBytes(src.Data);
            BgraImage want = new(w, h, (byte[])src.Data.Clone()), got = new(w, h, (byte[])src.Data.Clone());
            ReferenceSdr(src, want, r, block, seed, origin);
            Redaction.PrivateBlocks(src, got, r, block, seed, origin);
            Assert.Equal(want.Data, got.Data);

            var hdr = new HalfImage(w, h);
            for (int i = 0; i < hdr.Data.Length; i++) hdr.Data[i] = t % 4 == 0 ? (ushort)0x3C00 : Transfer.FloatToHalf((float)rng.NextDouble() * 12f);
            var wantHdr = new HalfImage(w, h); hdr.Data.CopyTo(wantHdr.Data, 0);
            float white = (float)(0.5 + rng.NextDouble() * 4);
            ReferenceHdr(wantHdr, r, block, seed, origin, white);
            HdrRedaction.PrivateBlocks(hdr, r, block, seed, origin, white);
            Assert.Equal(wantHdr.Data, hdr.Data);
        }
    }
}
