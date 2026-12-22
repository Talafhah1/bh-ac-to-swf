using System.IO.Compression;
using System.Text;

namespace AcToSwf;

/// <summary>Little-endian bytes plus SWF's MSB-first bit fields.</summary>
public sealed class SwfWriter
{
    byte[] _b = new byte[256];
    int _n, _bit; // _bit = bits already used in the last byte (0 = aligned)

    public int Length => _n;
    public ReadOnlySpan<byte> Span => _b.AsSpan(0, _n);

    void Grow(int extra) { if (_n + extra > _b.Length) Array.Resize(ref _b, Math.Max(_b.Length * 2, _n + extra)); }

    public void Align() => _bit = 0;
    public void U8(int v) { _bit = 0; Grow(1); _b[_n++] = (byte)v; }
    public void U16(int v) { U8(v); U8(v >> 8); }
    public void U32(uint v) { U16((int)(v & 0xFFFF)); U16((int)(v >> 16)); }
    public void Bytes(ReadOnlySpan<byte> s) { _bit = 0; Grow(s.Length); s.CopyTo(_b.AsSpan(_n)); _n += s.Length; }
    public void Str(string s) { Bytes(Encoding.UTF8.GetBytes(s)); U8(0); }

    public void UB(int bits, uint v)
    {
        while (bits > 0)
        {
            if (_bit == 0) { Grow(1); _b[_n++] = 0; }
            int take = Math.Min(8 - _bit, bits);
            uint chunk = v >> (bits - take) & ((1u << take) - 1);
            _b[_n - 1] |= (byte)(chunk << (8 - _bit - take));
            _bit = (_bit + take) & 7;
            bits -= take;
        }
    }
    public void SB(int bits, int v) => UB(bits, (uint)v);

    public static int SBits(int v) => 33 - int.LeadingZeroCount(v < 0 ? ~v : v);
    public static int UBits(int v) => 32 - int.LeadingZeroCount(v);
    public static int SBits(int a, int b) => Math.Max(SBits(a), SBits(b));

    public void Rect(int xMin, int xMax, int yMin, int yMax)
    {
        Align();
        int n = Math.Max(SBits(xMin, xMax), SBits(yMin, yMax));
        UB(5, (uint)n); SB(n, xMin); SB(n, xMax); SB(n, yMin); SB(n, yMax);
        Align();
    }

    static int Fixed(double v) => (int)Math.Clamp(Math.Round(v * 65536), -(1 << 30), (1 << 30) - 1);
    static int Twips(double v) => (int)Math.Clamp(Math.Round(v), -(1 << 30), (1 << 30) - 1);

    public void Matrix(in Matrix m)
    {
        Align();
        int a = Fixed(m.ScaleX), d = Fixed(m.ScaleY), b = Fixed(m.Skew0), c = Fixed(m.Skew1), x = Twips(m.X), y = Twips(m.Y);
        void Pair(int p, int q) { int n = SBits(p, q); UB(5, (uint)n); SB(n, p); SB(n, q); }
        if (a == 65536 && d == 65536) UB(1, 0); else { UB(1, 1); Pair(a, d); }
        if (b == 0 && c == 0) UB(1, 0); else { UB(1, 1); Pair(b, c); }
        if (x == 0 && y == 0) UB(5, 0); else Pair(x, y);
        Align();
    }

    public void ColorTransform(int[] c)
    {
        Align();
        bool mult = c[0] != 256 || c[1] != 256 || c[2] != 256 || c[3] != 256, add = c[4] != 0 || c[5] != 0 || c[6] != 0 || c[7] != 0;
        int n = 1;
        for (int i = mult ? 0 : 4; i < (add ? 8 : 4); i++) n = Math.Max(n, SBits(c[i]));
        if (n > 15) throw new InvalidDataException("colour transform out of range");
        UB(1, add ? 1u : 0); UB(1, mult ? 1u : 0); UB(4, (uint)n);
        if (mult) for (int i = 0; i < 4; i++) SB(n, c[i]);
        if (add) for (int i = 4; i < 8; i++) SB(n, c[i]);
        Align();
    }

    public void Tag(int code, SwfWriter? body = null)
    {
        int len = body?.Length ?? 0;
        if (len < 63) U16(code << 6 | len);
        else { U16(code << 6 | 63); U32((uint)len); }
        if (body != null) Bytes(body.Span);
    }

    /// <summary>Wraps a tag stream in a zlib-compressed SWF 15 container.</summary>
    public static byte[] Container(SwfWriter tags, int width, int height, int fps)
    {
        var body = new SwfWriter();
        body.Rect(0, width * 20, 0, height * 20);
        body.U16(fps << 8);
        body.U16(1);
        body.Bytes(tags.Span);
        using var ms = new MemoryStream();
        ms.Write("CWS\x0f"u8);
        ms.Write(BitConverter.GetBytes((uint)(body.Length + 8)));
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, true)) z.Write(body.Span);
        return ms.ToArray();
    }
}
