using System.Net;
using System.Text;

namespace AcToSwf;

public sealed class Converter(FontLibrary fonts)
{
    public sealed record Result(byte[] Swf, List<string> Warnings);

    public Result Convert(byte[] data)
    {
        var ac = new AcFile(data);
        var warnings = new List<string>();
        var w = new SwfWriter();

        var attr = new SwfWriter(); attr.U32(8); w.Tag(69, attr); // ActionScript 3
        var bg = new SwfWriter(); bg.U8(0x66); bg.U8(0x66); bg.U8(0x66); w.Tag(9, bg);
        var scene = new SwfWriter(); scene.U8(1); scene.U8(0); scene.Str("Scene 1"); scene.U8(0); w.Tag(86, scene);

        // Definitions, dependencies first.
        var state = new byte[ac.CharCount];
        var sprites = new Dictionary<int, Sprite>();
        int strokes = 0, dangling = 0, bitmaps = 0;
        void Define(int id)
        {
            if ((uint)id >= (uint)state.Length || state[id] != 0) return;
            state[id] = 1;
            var (type, index) = ac.Char(id);
            switch (type)
            {
                case CharType.Shape:
                    var shape = ac.GetShape(index);
                    if (shape.LineStyleCount > 0) strokes++;
                    if (shape.Fills.Any(f => f.Type >= 0x40)) bitmaps++;
                    var (tag, body) = ShapeEncoder.Encode(id, shape);
                    w.Tag(tag, body);
                    break;
                case CharType.Font:
                    DefineFont(w, id, ac.GetFontName(index), warnings);
                    break;
                case CharType.Text:
                    var text = ac.GetText(index);
                    if ((Reverse(text.Flags1) & 1) != 0) Define(text.FontId);
                    var (ft, fi) = ac.Char(text.FontId);
                    DefineText(w, id, text, ft == CharType.Font ? ac.GetFontName(fi) : null);
                    break;
                case CharType.Sprite:
                    var sprite = ac.GetSprite(index);
                    sprites[id] = sprite;
                    foreach (var f in sprite.Frames)
                    {
                        dangling += f.Placements.RemoveAll(p => ac.Char(p.CharId).Type == CharType.None);
                        foreach (var p in f.Placements) Define(p.CharId);
                    }
                    DefineSprite(w, id, sprite);
                    break;
                case CharType.None: break;
                default: throw new InvalidDataException($"unknown character type {(int)type}");
            }
        }
        for (int id = 1; id < ac.CharCount; id++) Define(id);

        if (ac.Symbols.Count > 0)
        {
            var abc = new SwfWriter(); abc.U32(1); abc.Str("");
            abc.Bytes(AbcBuilder.Build(ac.Symbols.Select(s => new AbcBuilder.Class(
                s.Name, ac.Char(s.Id).Type == CharType.Font, sprites.GetValueOrDefault(s.Id)?.Palette ?? []))));
            w.Tag(82, abc);
            var sym = new SwfWriter(); sym.U16(ac.Symbols.Count);
            foreach (var (name, id) in ac.Symbols) { sym.U16(id); sym.Str(name); }
            w.Tag(76, sym);
        }
        w.Tag(1);
        w.Tag(0);

        if (strokes > 0) warnings.Add($"{strokes} shape(s) had strokes; .ac keeps no stroke geometry, so they are missing");
        if (bitmaps > 0) warnings.Add($"{bitmaps} shape(s) use bitmap fills; .ac keeps no bitmap data");
        if (dangling > 0) warnings.Add($"{dangling} placement(s) of characters that are not in the .ac were dropped");
        return new(SwfWriter.Container(w, 1280, 720, 24), warnings);
    }

    // ---- sprites --------------------------------------------------------------------------------

    static readonly int[] IdentityColor = [256, 256, 256, 256, 0, 0, 0, 0];

    /// <summary>.ac has the full display list of every frame, SWF wants the difference from the previous one.</summary>
    static void DefineSprite(SwfWriter w, int id, Sprite sprite)
    {
        var s = new SwfWriter();
        s.U16(id);
        s.U16(sprite.Frames.Count);
        var current = new SortedDictionary<int, Placement>();
        foreach (var frame in sprite.Frames)
        {
            var next = new SortedDictionary<int, Placement>();
            foreach (var p in frame.Placements) next[p.Depth] = p;

            foreach (var label in frame.Labels) { var l = new SwfWriter(); l.Str(label); s.Tag(43, l); }
            foreach (var (depth, old) in current.ToList())
                if (!next.TryGetValue(depth, out var p) || !SameInstance(old, p))
                {
                    var r = new SwfWriter(); r.U16(depth); s.Tag(28, r);
                    current.Remove(depth);
                }
            foreach (var (depth, p) in next)
            {
                current.TryGetValue(depth, out var old);
                if (!ReferenceEquals(old, p)) Place(s, p, old);
            }
            s.Tag(1);
            current = next;
        }
        s.Tag(0);
        w.Tag(39, s);
    }

    static bool SameInstance(Placement a, Placement b) =>
        ReferenceEquals(a, b) || (a.CharId == b.CharId && a.CreatedOnFrame == b.CreatedOnFrame && a.Name == b.Name && a.ClipDepth == b.ClipDepth);

    static void Place(SwfWriter s, Placement p, Placement? old)
    {
        var color = p.Color ?? (old?.Color != null ? IdentityColor : null);
        var w = new SwfWriter();
        bool fresh = old == null;
        w.U8((fresh ? 2 : 1) | 4 | (color != null ? 8 : 0) | (fresh && p.Name != "" ? 32 : 0) | (fresh && p.ClipDepth != 0 ? 64 : 0));
        w.U16(p.Depth);
        if (fresh) w.U16(p.CharId);
        w.Matrix(p.Matrix);
        if (color != null) w.ColorTransform(color);
        if (fresh && p.Name != "") w.Str(p.Name);
        if (fresh && p.ClipDepth != 0) w.U16(p.ClipDepth);
        s.Tag(26, w);
    }

    // ---- text -----------------------------------------------------------------------------------

    static int Reverse(byte b) { int r = 0; for (int i = 0; i < 8; i++) r |= (b >> i & 1) << (7 - i); return r; }

    static void DefineText(SwfWriter w, int id, Text t, string? font)
    {
        // Same flag bytes as DefineEditText, only stored LSB first.
        int f1 = Reverse(t.Flags1), f2 = Reverse(t.Flags2) & 0x7F;
        bool html = (f2 & 2) != 0;
        f1 = t.Value.Length > 0 ? f1 | 0x80 : f1 & 0x7F;
        var s = new SwfWriter();
        s.U16(id);
        s.Rect(t.XMin, t.XMax, t.YMin, t.YMax);
        s.U8(f1); s.U8(f2);
        if ((f1 & 1) != 0) { s.U16(t.FontId); s.U16(t.Height); }
        if ((f1 & 4) != 0) { s.U8(t.R); s.U8(t.G); s.U8(t.B); s.U8(t.A); }
        if ((f1 & 2) != 0) s.U16(t.MaxLength);
        if ((f2 & 0x20) != 0) { s.U8(t.Align); s.U16(t.LeftMargin); s.U16(t.RightMargin); s.U16(t.Indent); s.U16(t.Leading); }
        s.Str("");
        if (t.Value.Length > 0) s.Str(html ? Html(t, font) : t.Value);
        w.Tag(37, s);
    }

    /// <summary>The .ac has the field's HTML with the tags stripped but entities intact, so the text must not be escaped again.</summary>
    static string Html(Text t, string? font)
    {
        string align = t.Align switch { 1 => "right", 2 => "center", 3 => "justify", _ => "left" };
        string face = font == null ? "" : $"face=\"{WebUtility.HtmlEncode(font)}\" ";
        var sb = new StringBuilder();
        foreach (var line in t.Value.Replace("\r\n", "\r").Replace('\n', '\r').TrimEnd('\r').Split('\r'))
            sb.Append($"<p align=\"{align}\"><font {face}size=\"{t.Height / 20}\" color=\"#{t.R:x2}{t.G:x2}{t.B:x2}\">")
              .Append(line).Append("</font></p>");
        return sb.ToString();
    }

    // ---- fonts ----------------------------------------------------------------------------------

    void DefineFont(SwfWriter w, int id, string name, List<string> warnings)
    {
        var ttf = fonts.Find(name);
        if (ttf == null) warnings.Add($"no font file for \"{name}\"; text will use a device font");
        var glyphs = ttf?.Glyphs ?? [];
        var s = new SwfWriter();
        s.U16(id);
        // layout, wide offsets, wide codes. No bold/italic flag: the weight is already part of the name.
        s.U8(0x80 | 0x08 | 0x04);
        s.U8(1);
        var n = Encoding.UTF8.GetBytes(name);
        s.U8(n.Length + 1); s.Bytes(n); s.U8(0);
        s.U16(glyphs.Count);
        if (glyphs.Count > 0)
        {
            uint offset = (uint)(glyphs.Count + 1) * 4;
            foreach (var g in glyphs) { s.U32(offset); offset += (uint)g.Shape.Length; }
            s.U32(offset);
            foreach (var g in glyphs) s.Bytes(g.Shape.Span);
            foreach (var g in glyphs) s.U16(g.Code);
        }
        else s.U32(4);
        s.U16(ttf?.Ascent ?? 0); s.U16(ttf?.Descent ?? 0); s.U16(ttf?.Leading ?? 0);
        foreach (var g in glyphs) s.U16(g.Advance);
        foreach (var g in glyphs) s.Rect(0, 0, 0, 0);
        s.U16(0); // no kerning
        w.Tag(75, s);
    }
}
