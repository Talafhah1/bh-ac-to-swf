using System.Buffers.Binary;
using System.Text;

namespace AcToSwf;

public enum CharType : byte { None = 0, Sprite = 1, Text = 2, Font = 3, Shape = 4 }

/// <summary>
/// Reader for .ac files. An .ac is a memory dump of flat C++ arrays: 25 u32 counts, then each
/// array back to back (no alignment between arrays), then the symbol table. Pointers inside the
/// structs are stale and uninitialised padding is 0xCD, so both are ignored. See FORMAT.md.
/// </summary>
public sealed class AcFile
{
    // Element size of every section, in file order.
    static readonly int[] Sizes = [4, 14, 64, 72, 24, 32, 24, 48, 48, 24, 16, 48, 24, 36, 5, 1, 1, 2, 2, 4, 4, 20, 1, 2];
    const int HeaderSize = 25 * 4;

    enum S
    {
        Chars, Shapes, Texts, Sprites, Fonts, FocalGradients, Gradients, Matrices, Fills, Lines, Rects, Placements,
        Labels, ColorTransforms, GradientStops, PathBits, PathCoords, ContourLengths, DisplayLists, Palette,
        FrameOffsets, Paths, Strings, Unknown
    }

    readonly byte[] _d;
    readonly int[] _count = new int[24];
    readonly int[] _start = new int[24];

    public List<(string Name, int Id)> Symbols { get; } = [];
    public int CharCount => _count[(int)S.Chars];

    public AcFile(byte[] data)
    {
        _d = data;
        if (data.Length < HeaderSize) throw new InvalidDataException("file is too small to be an .ac");
        long pos = HeaderSize;
        for (int i = 0; i < 24; i++)
        {
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i * 4));
            _start[i] = (int)pos;
            pos += (long)n * Sizes[i];
            if (pos > data.Length) throw new InvalidDataException($"not a valid .ac (section {(S)i} runs past the end of the file)");
            _count[i] = (int)n;
        }
        uint symbols = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(24 * 4));
        int p = (int)pos;
        for (uint i = 0; i < symbols; i++)
        {
            if (p + 8 > data.Length) throw new InvalidDataException("truncated symbol table");
            ulong len = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(p));
            if (len > (ulong)(data.Length - p - 8)) throw new InvalidDataException("bad symbol name length");
            string name = Encoding.UTF8.GetString(data, p + 8, (int)len);
            p += 8 + (int)len;
            Symbols.Add((name, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p))));
            p += 2;
        }
        if (p != data.Length) throw new InvalidDataException($"{data.Length - p} unexpected bytes after the symbol table");
    }

    ReadOnlySpan<byte> At(S s, int i)
    {
        if ((uint)i >= (uint)_count[(int)s]) throw new InvalidDataException($"{s} index {i} out of range");
        return _d.AsSpan(_start[(int)s] + i * Sizes[(int)s], Sizes[(int)s]);
    }
    static int U16(ReadOnlySpan<byte> r, int o) => BinaryPrimitives.ReadUInt16LittleEndian(r[o..]);
    static int I32(ReadOnlySpan<byte> r, int o) => BinaryPrimitives.ReadInt32LittleEndian(r[o..]);
    static double F64(ReadOnlySpan<byte> r, int o) => BinaryPrimitives.ReadDoubleLittleEndian(r[o..]);

    string Str(ReadOnlySpan<byte> r, int o)
    {
        int off = U16(r, o), len = U16(r, o + 2);
        if (len == 0) return "";
        if (off + len > _count[(int)S.Strings]) throw new InvalidDataException("string out of range");
        return Encoding.UTF8.GetString(_d, _start[(int)S.Strings] + off, len);
    }

    public (CharType Type, int Index) Char(int id)
    {
        if ((uint)id >= (uint)CharCount) return default;
        var r = At(S.Chars, id);
        return ((CharType)r[0], U16(r, 2));
    }

    // ---- shapes ---------------------------------------------------------------------------------

    public Shape GetShape(int index)
    {
        var r = At(S.Shapes, index);
        int fill0 = U16(r, 2), path0 = U16(r, 6), fills = U16(r, 8), lines = U16(r, 10), paths = U16(r, 12);
        var shape = new Shape { LineStyleCount = lines };
        for (int i = 0; i < fills; i++) shape.Fills.Add(GetFill(fill0 + i));
        for (int i = 0; i < paths; i++) shape.Paths.Add(GetPath(path0 + i));
        return shape;
    }

    Fill GetFill(int index)
    {
        var r = At(S.Fills, index);
        var f = new Fill { Type = r[44], R = r[40], G = r[41], B = r[42], A = r[43] };
        if (f.Type is not (0x10 or 0x12 or 0x13)) return f;

        f.Matrix = GetMatrix(U16(r, 0));
        var g = f.Type == 0x13 ? At(S.FocalGradients, U16(r, 4)) : At(S.Gradients, U16(r, 2));
        f.Spread = g[0];
        f.Interpolation = g[1];
        if (f.Type == 0x13) f.Focal = F64(g, 24);
        int first = U16(g, 16);
        for (int i = 0; i < g[2]; i++)
        {
            var s = At(S.GradientStops, first + i);
            f.Stops.Add((s[0], s[1], s[2], s[3], s[4]));
        }
        return f;
    }

    Path GetPath(int index)
    {
        var r = At(S.Paths, index);
        var bits = new PathReader(_d, _start[(int)S.PathBits] + I32(r, 0), _start[(int)S.PathCoords] + I32(r, 4));
        int lengths = I32(r, 8), contours = U16(r, 16);
        var path = new Path { Fill = I32(r, 12) };
        for (int c = 0; c < contours; c++)
        {
            int n = U16(At(S.ContourLengths, lengths + c), 0);
            path.Contours.Add(bits.ReadContour(n));
        }
        return path;
    }

    /// <summary>
    /// Commands live in an LSB-first bit stream, their operands in a separate byte stream.
    /// command  = code(dx) code(dy) curve?1:0 [4 x control point width: 1 = f32, 0 = i16]
    /// code     = 0: i8 delta | 10: i16 delta | 110: unchanged, no operand | 111: absolute i32
    /// Control points are absolute. The first command is the move.
    /// Curves are quadratics that were raised to cubics (hence all the thirds), so this lowers them back.
    /// </summary>
    ref struct PathReader(byte[] d, int bitStart, int coord)
    {
        long _bit = (long)bitStart * 8;
        int _coord = coord;

        int Bit() { int v = d[_bit >> 3] >> (int)(_bit & 7) & 1; _bit++; return v; }
        int Code() => Bit() == 0 ? 0 : Bit() == 0 ? 1 : Bit() == 0 ? 2 : 3;
        int I16() { _coord += 2; return BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(_coord - 2)); }
        int EndPoint(int code, int previous)
        {
            switch (code)
            {
                case 0: return previous + (sbyte)d[_coord++];
                case 1: return previous + I16();
                case 2: return previous;
                default: _coord += 4; return BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(_coord - 4));
            }
        }
        double Control(bool isFloat)
        {
            if (!isFloat) return I16();
            _coord += 4;
            return BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(_coord - 4));
        }

        public List<Edge> ReadContour(int commands)
        {
            var edges = new List<Edge>(Math.Max(0, commands - 1));
            int x = 0, y = 0;
            Span<bool> wide = stackalloc bool[4];
            for (int i = 0; i < commands; i++)
            {
                int cx = Code(), cy = Code();
                bool curve = Bit() == 1;
                if (curve) for (int k = 0; k < 4; k++) wide[k] = Bit() == 1;
                int nx = EndPoint(cx, x), ny = EndPoint(cy, y);
                if (curve)
                {
                    double ax = Control(wide[0]), ay = Control(wide[1]), bx = Control(wide[2]), by = Control(wide[3]);
                    // c1 = (p0 + 2q) / 3, c2 = (p1 + 2q) / 3
                    int qx = (int)Math.Round((3 * (ax + bx) - x - nx) / 4), qy = (int)Math.Round((3 * (ay + by) - y - ny) / 4);
                    if (i > 0) edges.Add(new Edge(x, y, qx, qy, nx, ny, true));
                }
                else if (i > 0) edges.Add(new Edge(x, y, 0, 0, nx, ny, false));
                x = nx; y = ny;
            }
            if (edges.Count > 0 && (edges[0].X0 != x || edges[0].Y0 != y)) throw new InvalidDataException("path outline does not close; the path data was misread");
            return edges;
        }
    }

    // ---- everything else ------------------------------------------------------------------------

    Matrix GetMatrix(int index)
    {
        var r = At(S.Matrices, index);
        return new Matrix(F64(r, 0), F64(r, 8), F64(r, 16), F64(r, 24), F64(r, 32), F64(r, 40));
    }

    public Text GetText(int index)
    {
        var r = At(S.Texts, index);
        var b = At(S.Rects, U16(r, 32));
        return new Text
        {
            Value = Str(r, 16),
            XMin = I32(b, 0), XMax = I32(b, 4), YMin = I32(b, 8), YMax = I32(b, 12),
            R = r[34], G = r[35], B = r[36], A = r[37],
            FontId = U16(r, 40), Height = U16(r, 42), MaxLength = U16(r, 44),
            LeftMargin = U16(r, 46), RightMargin = U16(r, 48), Indent = U16(r, 50), Leading = U16(r, 52),
            Align = r[54], Flags1 = r[55], Flags2 = r[56],
        };
    }

    public string GetFontName(int index) => Str(At(S.Fonts, index), 16);

    public Sprite GetSprite(int index)
    {
        var r = At(S.Sprites, index);
        int frames = U16(r, 4), labels = I32(r, 40), colors = U16(r, 56);
        int lists = I32(r, 60), offsets = U16(r, 64), placement0 = U16(r, 66), label0 = U16(r, 68), color0 = U16(r, 70);

        var sprite = new Sprite();
        var cache = new Dictionary<int, Placement>();
        // Entry 0 is the empty display list from before the first frame.
        for (int f = 1; f <= frames; f++)
        {
            int n = U16(At(S.DisplayLists, lists + f), 0), at = I32(At(S.FrameOffsets, offsets + f), 0);
            var frame = new Frame();
            for (int i = 0; i < n; i++)
            {
                int p = placement0 + U16(At(S.DisplayLists, at + i), 0);
                if (!cache.TryGetValue(p, out var placement)) cache[p] = placement = GetPlacement(p);
                frame.Placements.Add(placement);
            }
            sprite.Frames.Add(frame);
        }
        for (int i = 0; i < labels; i++)
        {
            var l = At(S.Labels, label0 + i);
            int f = I32(l, 0);
            if (f >= 1 && f <= frames) sprite.Frames[f - 1].Labels.Add(Str(l, 16));
        }
        for (int i = 0; i < colors; i++) sprite.Palette.Add((uint)I32(At(S.Palette, color0 + i), 0));
        return sprite;
    }

    Placement GetPlacement(int index)
    {
        var r = At(S.Placements, index);
        var p = new Placement
        {
            Name = Str(r, 8), Matrix = GetMatrix(U16(r, 34)), Depth = U16(r, 38), CharId = U16(r, 40),
            ClipDepth = U16(r, 42), CreatedOnFrame = U16(r, 44),
        };
        if (r[33] != 0)
        {
            var c = At(S.ColorTransforms, U16(r, 36)); // first 4 bytes are junk
            p.Color = new int[8];
            for (int i = 0; i < 8; i++) p.Color[i] = I32(c, 4 + i * 4);
        }
        return p;
    }
}

public readonly record struct Matrix(double ScaleX, double ScaleY, double Skew0, double Skew1, double X, double Y);
public readonly record struct Edge(int X0, int Y0, int Cx, int Cy, int X1, int Y1, bool Curve);

public sealed class Fill
{
    public byte Type, R, G, B, A, Spread, Interpolation;
    public Matrix Matrix = new(1, 1, 0, 0, 0, 0);
    public double Focal;
    public List<(byte Ratio, byte R, byte G, byte B, byte A)> Stops = [];
}

public sealed class Path
{
    public int Fill; // 1-based index into the shape's fills
    public List<List<Edge>> Contours = [];
}

public sealed class Shape
{
    public int LineStyleCount;
    public List<Fill> Fills = [];
    public List<Path> Paths = [];
}

public sealed class Text
{
    public string Value = "";
    public int XMin, XMax, YMin, YMax, FontId, Height, MaxLength, LeftMargin, RightMargin, Indent, Leading;
    public byte R, G, B, A, Align, Flags1, Flags2;
}

public sealed class Placement
{
    public string Name = "";
    public Matrix Matrix;
    public int[]? Color; // mult RGBA (256 = 1.0) then add RGBA
    public int Depth, CharId, ClipDepth, CreatedOnFrame;
}

public sealed class Frame
{
    public List<string> Labels = [];
    public List<Placement> Placements = [];
}

public sealed class Sprite
{
    public List<Frame> Frames = [];
    public List<uint> Palette = [];
}
