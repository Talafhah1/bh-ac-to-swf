namespace AcToSwf;

/// <summary>
/// .ac stores every fill as its own closed outline, whereas SWF stores each edge once with the fill on either side.
/// This pairs the outlines back up, and splits overlapping artwork into style layers so z-order survives.
/// </summary>
public static class ShapeEncoder
{
    readonly record struct Key(int X0, int Y0, int Cx, int Cy, int X1, int Y1, bool Curve);

    sealed class OutEdge { public Edge E; public int F0, F1; }

    public static (int Tag, SwfWriter Body) Encode(int id, Shape shape)
    {
        var layers = SplitLayers(shape);
        bool v4 = shape.Fills.Any(f => f.Type == 0x13 || f.Stops.Count > 8 || f.Spread != 0 || f.Interpolation != 0);

        var w = new SwfWriter();
        w.U16(id);
        var (x0, x1, y0, y1) = Bounds(shape);
        w.Rect(x0, x1, y0, y1);
        if (v4) { w.Rect(x0, x1, y0, y1); w.U8(0); }

        int x = 0, y = 0;
        if (layers.Count == 0) { Styles(w, []); }
        for (int l = 0; l < layers.Count; l++)
        {
            var used = layers[l].Select(p => p.Fill).Distinct().Order().ToList();
            var fills = used.Select(i => shape.Fills[i - 1]).ToList();
            var remap = used.Select((f, i) => (f, i)).ToDictionary(t => t.f, t => t.i + 1);
            if (l > 0)
            {
                // StateNewStyles, plus clear both fills using the previous layer's index width.
                int old = SwfWriter.UBits(layers[l - 1].Select(p => p.Fill).Distinct().Count());
                w.UB(6, 0b010110); w.UB(old, 0); w.UB(old, 0);
            }
            Styles(w, fills);
            Edges(w, MergeEdges(layers[l], remap), SwfWriter.UBits(fills.Count), ref x, ref y);
        }
        w.UB(6, 0);
        return (v4 ? 83 : 32, w);
    }

    // ---- layers ---------------------------------------------------------------------------------

    static Key Canonical(in Edge e, out bool reversed)
    {
        reversed = (e.X0, e.Y0).CompareTo((e.X1, e.Y1)) > 0;
        return reversed ? new(e.X1, e.Y1, e.Cx, e.Cy, e.X0, e.Y0, e.Curve) : new(e.X0, e.Y0, e.Cx, e.Cy, e.X1, e.Y1, e.Curve);
    }

    /// <summary>
    /// Fill indices keep counting up across SWF style layers, so a layer boundary can only sit where every
    /// earlier path uses a lower index than every later one. Fills that share an edge stay in one layer,
    /// otherwise the seam between them would be anti-aliased twice.
    /// </summary>
    static List<List<Path>> SplitLayers(Shape shape)
    {
        var paths = shape.Paths.Where(p => p.Contours.Any(c => c.Count > 0)).ToList();
        foreach (var p in paths)
            if (p.Fill < 1 || p.Fill > shape.Fills.Count) throw new InvalidDataException($"path uses fill {p.Fill} of {shape.Fills.Count}");

        var layers = new List<List<Path>>();
        if (paths.Count == 0) return layers;
        var suffixMin = new int[paths.Count + 1];
        suffixMin[^1] = int.MaxValue;
        for (int i = paths.Count - 1; i >= 0; i--) suffixMin[i] = Math.Min(suffixMin[i + 1], paths[i].Fill);

        var edges = new HashSet<Key>();
        int start = 0, max = 0;
        for (int i = 0; i < paths.Count; i++)
        {
            max = Math.Max(max, paths[i].Fill);
            if (max >= suffixMin[i + 1]) continue;
            var group = paths.GetRange(start, i + 1 - start);
            var keys = group.SelectMany(p => p.Contours).SelectMany(c => c).Select(e => Canonical(e, out _)).ToList();
            if (layers.Count > 0 && keys.Any(edges.Contains)) layers[^1].AddRange(group);
            else { layers.Add(group); edges.Clear(); }
            edges.UnionWith(keys);
            start = i + 1;
        }
        return layers;
    }

    static List<OutEdge> MergeEdges(List<Path> paths, Dictionary<int, int> remap)
    {
        var result = new List<OutEdge>();
        var open = new Dictionary<Key, OutEdge>();
        foreach (var path in paths)
        {
            int fill = remap[path.Fill];
            // Winding tells us which side of the outline is inside (y points down).
            double area = 0;
            foreach (var c in path.Contours)
                foreach (var e in c)
                    area += e.Curve
                        ? ((double)e.X0 * e.Cy - (double)e.Cx * e.Y0 + (double)e.Cx * e.Y1 - (double)e.X1 * e.Cy) * 2 / 3 + ((double)e.X0 * e.Y1 - (double)e.X1 * e.Y0) / 3
                        : (double)e.X0 * e.Y1 - (double)e.X1 * e.Y0;
            bool insideRight = area > 0;
            foreach (var c in path.Contours)
                foreach (var e in c)
                {
                    if (e.X0 == e.X1 && e.Y0 == e.Y1 && (!e.Curve || (e.Cx == e.X0 && e.Cy == e.Y0))) continue;
                    var key = Canonical(e, out bool rev);
                    if (open.TryGetValue(key, out var o))
                    {
                        bool sameDirection = o.E.X0 == e.X0 && o.E.Y0 == e.Y0;
                        bool right = insideRight == sameDirection;
                        if (right ? o.F1 == 0 && o.F0 != fill : o.F0 == 0 && o.F1 != fill)
                        {
                            if (right) o.F1 = fill; else o.F0 = fill;
                            open.Remove(key);
                            continue;
                        }
                    }
                    var ne = new OutEdge { E = e };
                    if (insideRight) ne.F1 = fill; else ne.F0 = fill;
                    result.Add(ne);
                    open[key] = ne;
                }
        }
        return result;
    }

    // ---- encoding -------------------------------------------------------------------------------

    static void Styles(SwfWriter w, List<Fill> fills)
    {
        w.Align();
        if (fills.Count < 255) w.U8(fills.Count); else { w.U8(255); w.U16(fills.Count); }
        foreach (var f in fills)
        {
            w.U8(f.Type);
            if (f.Type == 0) { w.U8(f.R); w.U8(f.G); w.U8(f.B); w.U8(f.A); }
            else if (f.Type is 0x10 or 0x12 or 0x13)
            {
                w.Matrix(f.Matrix);
                w.U8(f.Spread << 6 | f.Interpolation << 4 | f.Stops.Count);
                foreach (var s in f.Stops) { w.U8(s.Ratio); w.U8(s.R); w.U8(s.G); w.U8(s.B); w.U8(s.A); }
                if (f.Type == 0x13) w.U16((int)Math.Round(f.Focal * 256));
            }
            else if (f.Type is >= 0x40 and <= 0x43) { w.U16(0xFFFF); w.Matrix(f.Matrix); } // bitmap was not kept in the .ac
            else throw new InvalidDataException($"unknown fill type 0x{f.Type:x2}");
        }
        w.U8(0); // no line styles
        w.UB(4, (uint)SwfWriter.UBits(fills.Count));
        w.UB(4, 0);
    }

    static void Edges(SwfWriter w, List<OutEdge> edges, int bits, ref int x, ref int y)
    {
        int f0 = 0, f1 = 0;
        foreach (var o in edges)
        {
            var e = o.E;
            bool move = e.X0 != x || e.Y0 != y, c0 = o.F0 != f0, c1 = o.F1 != f1;
            if (move || c0 || c1)
            {
                w.UB(6, (move ? 1u : 0) | (c0 ? 2u : 0) | (c1 ? 4u : 0));
                if (move)
                {
                    int n = SwfWriter.SBits(e.X0, e.Y0);
                    w.UB(5, (uint)n); w.SB(n, e.X0); w.SB(n, e.Y0);
                }
                if (c0) w.UB(bits, (uint)o.F0);
                if (c1) w.UB(bits, (uint)o.F1);
                f0 = o.F0; f1 = o.F1;
            }
            Edge(w, e);
            x = e.X1; y = e.Y1;
        }
    }

    public static void Edge(SwfWriter w, in Edge e)
    {
        const int Max = 65535; // 17-bit signed deltas
        if (e.Curve)
        {
            int cx = e.Cx - e.X0, cy = e.Cy - e.Y0, ax = e.X1 - e.Cx, ay = e.Y1 - e.Cy;
            int n = Math.Max(Math.Max(SwfWriter.SBits(cx, cy), SwfWriter.SBits(ax, ay)), 2);
            if (n > 17)
            {
                int px = (e.X0 + e.Cx) / 2, py = (e.Y0 + e.Cy) / 2, qx = (e.Cx + e.X1) / 2, qy = (e.Cy + e.Y1) / 2, mx = (px + qx) / 2, my = (py + qy) / 2;
                Edge(w, new(e.X0, e.Y0, px, py, mx, my, true));
                Edge(w, new(mx, my, qx, qy, e.X1, e.Y1, true));
                return;
            }
            w.UB(2, 0b10); w.UB(4, (uint)(n - 2));
            w.SB(n, cx); w.SB(n, cy); w.SB(n, ax); w.SB(n, ay);
            return;
        }
        int dx = e.X1 - e.X0, dy = e.Y1 - e.Y0;
        if (dx == 0 && dy == 0) return;
        if (Math.Abs(dx) > Max || Math.Abs(dy) > Max)
        {
            int mx = (e.X0 + e.X1) / 2, my = (e.Y0 + e.Y1) / 2;
            Edge(w, new(e.X0, e.Y0, 0, 0, mx, my, false));
            Edge(w, new(mx, my, 0, 0, e.X1, e.Y1, false));
            return;
        }
        int b = Math.Max(SwfWriter.SBits(dx, dy), 2);
        w.UB(2, 0b11); w.UB(4, (uint)(b - 2));
        if (dx != 0 && dy != 0) { w.UB(1, 1); w.SB(b, dx); w.SB(b, dy); }
        else if (dx == 0) { w.UB(2, 0b01); w.SB(b, dy); }
        else { w.UB(2, 0b00); w.SB(b, dx); }
    }

    static (int, int, int, int) Bounds(Shape shape)
    {
        double x0 = double.MaxValue, x1 = double.MinValue, y0 = double.MaxValue, y1 = double.MinValue;
        void Add(double x, double y) { x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
        static double Extreme(double a, double c, double b)
        {
            double d = a - 2 * c + b, t = d == 0 ? 0 : (a - c) / d;
            return t is > 0 and < 1 ? (1 - t) * (1 - t) * a + 2 * t * (1 - t) * c + t * t * b : a;
        }
        foreach (var e in shape.Paths.SelectMany(p => p.Contours).SelectMany(c => c))
        {
            Add(e.X0, e.Y0); Add(e.X1, e.Y1);
            if (e.Curve) Add(Extreme(e.X0, e.Cx, e.X1), Extreme(e.Y0, e.Cy, e.Y1));
        }
        if (x0 > x1) return (0, 0, 0, 0);
        return ((int)Math.Floor(x0), (int)Math.Ceiling(x1), (int)Math.Floor(y0), (int)Math.Ceiling(y1));
    }
}
