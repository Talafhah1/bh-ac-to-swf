using System.Buffers.Binary;
using System.Text;

namespace AcToSwf;

/// <summary>.ac files only name their fonts; the outlines come from the TrueType files in the dump's fonts folder.</summary>
public sealed class FontLibrary
{
    readonly Dictionary<string, Lazy<TtfFont>> _fonts = [];

    public FontLibrary(string? directory)
    {
        if (directory == null) return;
        foreach (var f in Directory.EnumerateFiles(directory).Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)))
        {
            var data = File.ReadAllBytes(f);
            var lazy = new Lazy<TtfFont>(() => new TtfFont(data));
            foreach (var n in TtfFont.ReadNames(data)) _fonts.TryAdd(Normalize(n), lazy);
            _fonts.TryAdd(Normalize(System.IO.Path.GetFileNameWithoutExtension(f)), lazy);
        }
    }

    // The files are called e.g. "BMG Author" + "SemiBold" while the .ac says "Author Semibold".
    static string Normalize(string s)
    {
        s = new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return s.StartsWith("bmg") ? s[3..] : s;
    }

    public TtfFont? Find(string name) => _fonts.TryGetValue(Normalize(name), out var f) ? f.Value : null;
}

public sealed class TtfFont
{
    public sealed record Glyph(int Code, SwfWriter Shape, int Advance);
    public List<Glyph> Glyphs { get; } = [];
    public int Ascent, Descent, Leading;

    readonly byte[] _d;
    readonly Dictionary<string, int> _tables;
    readonly double _scale;
    readonly bool _longLoca;
    readonly int _numGlyphs;

    static int U16(byte[] d, int o) => BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(o));
    static int I16(byte[] d, int o) => BinaryPrimitives.ReadInt16BigEndian(d.AsSpan(o));
    static int U32(byte[] d, int o) => (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o));

    static Dictionary<string, int> Tables(byte[] d)
    {
        var t = new Dictionary<string, int>();
        for (int i = 0; i < U16(d, 4); i++) t[Encoding.ASCII.GetString(d, 12 + i * 16, 4)] = U32(d, 12 + i * 16 + 8);
        return t;
    }

    /// <summary>Full name, and family + style, from the name table.</summary>
    public static IEnumerable<string> ReadNames(byte[] d)
    {
        if (!Tables(d).TryGetValue("name", out int o)) yield break;
        var names = new Dictionary<int, string>();
        for (int i = 0; i < U16(d, o + 2); i++)
        {
            int r = o + 6 + i * 12, id = U16(d, r + 6);
            var enc = U16(d, r) == 1 ? Encoding.Latin1 : Encoding.BigEndianUnicode;
            names.TryAdd(id, enc.GetString(d, o + U16(d, o + 4) + U16(d, r + 10), U16(d, r + 8)));
        }
        if (names.TryGetValue(4, out var full)) yield return full;
        if (names.TryGetValue(16, out var fam) && names.TryGetValue(17, out var sub)) yield return fam + sub;
        if (names.TryGetValue(1, out fam) && names.TryGetValue(2, out sub)) { yield return fam + sub; if (sub == "Regular") yield return fam; }
    }

    public TtfFont(byte[] data)
    {
        _d = data;
        _tables = Tables(data);
        int head = _tables["head"], hhea = _tables["hhea"], hmtx = _tables["hmtx"];
        _scale = 20480.0 / U16(data, head + 18); // DefineFont3 em square
        _longLoca = I16(data, head + 50) != 0;
        _numGlyphs = U16(data, _tables["maxp"] + 4);
        Ascent = S(I16(data, hhea + 4)); Descent = S(-I16(data, hhea + 6)); Leading = S(I16(data, hhea + 8));
        int metrics = U16(data, hhea + 34);
        foreach (var (code, gid) in ReadCmap())
        {
            if (gid >= _numGlyphs) continue;
            var w = new SwfWriter();
            w.UB(4, 1); w.UB(4, 0);
            int x = 0, y = 0; bool first = true;
            foreach (var c in Contours(gid, 0)) Write(w, c, ref x, ref y, ref first);
            w.UB(6, 0); w.Align();
            Glyphs.Add(new(code, w, S(U16(data, hmtx + Math.Min(gid, metrics - 1) * 4))));
        }
    }

    int S(double v) => (int)Math.Round(v * _scale);

    SortedDictionary<int, int> ReadCmap()
    {
        var map = new SortedDictionary<int, int>();
        int cmap = _tables["cmap"], sub = -1;
        for (int i = 0; i < U16(_d, cmap + 2); i++)
        {
            int r = cmap + 4 + i * 8, o = cmap + U32(_d, r + 4), platform = U16(_d, r);
            if (U16(_d, o) == 4 && (sub < 0 || platform == 3)) sub = o;
        }
        if (sub < 0) return map;
        int seg = U16(_d, sub + 6) / 2, ends = sub + 14, starts = ends + seg * 2 + 2, deltas = starts + seg * 2, ranges = deltas + seg * 2;
        for (int s = 0; s < seg; s++)
        {
            int start = U16(_d, starts + s * 2), end = U16(_d, ends + s * 2), delta = U16(_d, deltas + s * 2), range = U16(_d, ranges + s * 2);
            for (int c = start; c <= end && c != 0xFFFF; c++)
            {
                int g = c;
                if (range != 0)
                {
                    int at = ranges + s * 2 + range + (c - start) * 2;
                    g = at + 2 <= _d.Length ? U16(_d, at) : 0;
                    if (g == 0) continue;
                }
                g = (g + delta) & 0xFFFF;
                if (g != 0) map[c] = g;
            }
        }
        return map;
    }

    readonly record struct Pt(double X, double Y, bool On);

    List<List<Pt>> Contours(int gid, int depth)
    {
        var result = new List<List<Pt>>();
        if (gid >= _numGlyphs || depth > 8) return result;
        int loca = _tables["loca"], glyf = _tables["glyf"];
        int a = _longLoca ? U32(_d, loca + gid * 4) : U16(_d, loca + gid * 2) * 2, b = _longLoca ? U32(_d, loca + gid * 4 + 4) : U16(_d, loca + gid * 2 + 2) * 2;
        if (a == b) return result;
        int p = glyf + a, n = I16(_d, p);
        p += 10;
        if (n < 0)
        {
            int flags;
            do
            {
                flags = U16(_d, p); int child = U16(_d, p + 2); p += 4;
                double dx, dy, m00 = 1, m01 = 0, m10 = 0, m11 = 1;
                if ((flags & 1) != 0) { dx = I16(_d, p); dy = I16(_d, p + 2); p += 4; } else { dx = (sbyte)_d[p]; dy = (sbyte)_d[p + 1]; p += 2; }
                if ((flags & 2) == 0) dx = dy = 0; // point matching: not used by these fonts
                double F() { p += 2; return I16(_d, p - 2) / 16384.0; }
                if ((flags & 8) != 0) m00 = m11 = F();
                else if ((flags & 0x40) != 0) { m00 = F(); m11 = F(); }
                else if ((flags & 0x80) != 0) { m00 = F(); m01 = F(); m10 = F(); m11 = F(); }
                foreach (var c in Contours(child, depth + 1))
                    result.Add(c.ConvertAll(q => new Pt(q.X * m00 + q.Y * m10 + dx, q.X * m01 + q.Y * m11 + dy, q.On)));
            } while ((flags & 0x20) != 0);
            return result;
        }
        var ends = new int[n];
        for (int i = 0; i < n; i++, p += 2) ends[i] = U16(_d, p);
        int points = n == 0 ? 0 : ends[^1] + 1;
        p += 2 + U16(_d, p);
        var f = new byte[points];
        for (int i = 0; i < points;)
        {
            byte v = _d[p++]; f[i++] = v;
            if ((v & 8) != 0) for (int r = _d[p++]; r > 0 && i < points; r--) f[i++] = v;
        }
        int[] Axis(int small, int same)
        {
            var o = new int[points]; int v = 0;
            for (int i = 0; i < points; i++)
            {
                if ((f[i] & small) != 0) v += (f[i] & same) != 0 ? _d[p++] : -_d[p++];
                else if ((f[i] & same) == 0) { v += I16(_d, p); p += 2; }
                o[i] = v;
            }
            return o;
        }
        var xs = Axis(2, 16); var ys = Axis(4, 32);
        for (int c = 0, i = 0; c < n; c++)
        {
            var list = new List<Pt>();
            for (; i <= ends[c]; i++) list.Add(new(xs[i], ys[i], (f[i] & 1) != 0));
            if (list.Count > 1) result.Add(list);
        }
        return result;
    }

    void Write(SwfWriter w, List<Pt> c, ref int x, ref int y, ref bool first)
    {
        static Pt Mid(Pt a, Pt b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2, true);
        int start = c.FindIndex(q => q.On);
        var origin = start >= 0 ? c[start] : Mid(c[^1], c[0]);
        if (start < 0) start = -1;
        int sx = S(origin.X), sy = S(-origin.Y);
        w.UB(6, first ? 0b000011u : 1u); // move, and select the fill the first time
        int n = SwfWriter.SBits(sx, sy);
        w.UB(5, (uint)n); w.SB(n, sx); w.SB(n, sy);
        if (first) w.UB(1, 1);
        first = false;
        x = sx; y = sy;
        Pt? control = null;
        void To(Pt q, ref int x, ref int y)
        {
            int nx = S(q.X), ny = S(-q.Y);
            if (control is { } k) ShapeEncoder.Edge(w, new(x, y, S(k.X), S(-k.Y), nx, ny, true));
            else ShapeEncoder.Edge(w, new(x, y, 0, 0, nx, ny, false));
            x = nx; y = ny; control = null;
        }
        int count = start >= 0 ? c.Count - 1 : c.Count;
        for (int i = 1; i <= count; i++)
        {
            var q = c[(start + i) % c.Count];
            if (q.On) { To(q, ref x, ref y); continue; }
            if (control is { } k) To(Mid(k, q), ref x, ref y);
            control = q;
        }
        To(origin, ref x, ref y);
    }
}
