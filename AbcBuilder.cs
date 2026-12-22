using System.Text;

namespace AcToSwf;

/// <summary>
/// Emits the minimal AVM2 bytecode Flash needs to link the exported symbols: one empty dynamic class each.
/// Sprites with a colour-swap palette also get "this.a = [...]" on frame 1, which is what the PC files do.
/// </summary>
public static class AbcBuilder
{
    public sealed record Class(string Name, bool IsFont, List<uint> Palette);

    sealed class Pool<T> where T : notnull
    {
        readonly Dictionary<T, int> _index = [];
        public readonly List<T> Items = [];
        public int Add(T v)
        {
            if (!_index.TryGetValue(v, out int i)) { Items.Add(v); _index[v] = i = Items.Count; }
            return i;
        }
    }

    static void U30(SwfWriter w, int v)
    {
        uint u = (uint)v;
        while (u >= 0x80) { w.U8((int)(u & 0x7F) | 0x80); u >>= 7; }
        w.U8((int)u);
    }

    static readonly (string Ns, string Name)[] MovieClipChain =
    [
        ("", "Object"), ("flash.events", "EventDispatcher"), ("flash.display", "DisplayObject"), ("flash.display", "InteractiveObject"),
        ("flash.display", "DisplayObjectContainer"), ("flash.display", "Sprite"), ("flash.display", "MovieClip"),
    ];
    static readonly (string Ns, string Name)[] FontChain = [("", "Object"), ("flash.text", "Font")];

    public static ReadOnlySpan<byte> Build(IEnumerable<Class> source)
    {
        var classes = source.DistinctBy(c => c.Name).ToList();
        var ints = new Pool<int>(); var strings = new Pool<string>(); var spaces = new Pool<int>(); var names = new Pool<(int, int)>();
        int Name(string ns, string name) => names.Add((spaces.Add(strings.Add(ns)), strings.Add(name)));

        var bodies = new List<(int Method, int Stack, int Locals, int InitScope, int MaxScope, SwfWriter Code)>();
        int methods = 0;
        var instances = new SwfWriter(); var statics = new SwfWriter(); var scripts = new SwfWriter();
        const int GetLocal0 = 0xD0, PushScope = 0x30, ReturnVoid = 0x47;

        for (int i = 0; i < classes.Count; i++)
        {
            var c = classes[i];
            var chain = c.IsFont ? FontChain : MovieClipChain;
            int dot = c.Name.LastIndexOf('.');
            int name = Name(dot < 0 ? "" : c.Name[..dot], c.Name[(dot + 1)..]), parent = Name(chain[^1].Ns, chain[^1].Name);
            var colors = c.Palette.Where(v => v != 0).Distinct().ToList();
            int a = 0, frame1 = 0;

            int init = methods++;
            var code = new SwfWriter();
            code.U8(GetLocal0); code.U8(PushScope); code.U8(GetLocal0); code.U8(0x49); U30(code, 0); // constructsuper
            if (colors.Count > 0)
            {
                a = Name("", "a"); frame1 = Name("", "frame1");
                code.U8(0x5D); U30(code, Name("", "addFrameScript"));               // findpropstrict
                code.U8(0x24); code.U8(0);                                          // pushbyte 0
                code.U8(GetLocal0); code.U8(0x66); U30(code, frame1);               // getproperty
                code.U8(0x4F); U30(code, Name("", "addFrameScript")); U30(code, 2); // callpropvoid
            }
            code.U8(ReturnVoid);
            bodies.Add((init, 3, 1, chain.Length + 2, chain.Length + 3, code));

            int frameMethod = 0;
            if (colors.Count > 0)
            {
                frameMethod = methods++;
                var f = new SwfWriter();
                f.U8(GetLocal0); f.U8(PushScope); f.U8(GetLocal0);
                foreach (var v in colors) { f.U8(0x2D); U30(f, ints.Add((int)v)); } // pushint
                f.U8(0x56); U30(f, colors.Count);                                   // newarray
                f.U8(0x61); U30(f, a);                                              // setproperty
                f.U8(ReturnVoid);
                bodies.Add((frameMethod, colors.Count + 1, 1, chain.Length + 2, chain.Length + 3, f));
            }

            U30(instances, name); U30(instances, parent); instances.U8(0); U30(instances, 0); U30(instances, init);
            U30(instances, colors.Count > 0 ? 2 : 0);
            if (colors.Count > 0)
            {
                U30(instances, a); instances.U8(0); U30(instances, 0); U30(instances, Name("", "Array")); U30(instances, 0); // var a:Array
                U30(instances, frame1); instances.U8(1); U30(instances, 0); U30(instances, frameMethod);
            }

            int cinit = methods++;
            var s = new SwfWriter(); s.U8(GetLocal0); s.U8(PushScope); s.U8(ReturnVoid);
            bodies.Add((cinit, 1, 1, chain.Length + 1, chain.Length + 2, s));
            U30(statics, cinit); U30(statics, 0);

            int sinit = methods++;
            var g = new SwfWriter();
            g.U8(GetLocal0); g.U8(PushScope); g.U8(0x65); g.U8(0);                                  // getscopeobject 0
            foreach (var (ns, n) in chain) { g.U8(0x60); U30(g, Name(ns, n)); g.U8(PushScope); }    // getlex
            g.U8(0x60); U30(g, parent); g.U8(0x58); U30(g, i);                                      // newclass
            foreach (var _ in chain) g.U8(0x1D);                                                    // popscope
            g.U8(0x68); U30(g, name); g.U8(ReturnVoid);                                             // initproperty
            bodies.Add((sinit, 2, 1, 1, chain.Length + 2, g));
            U30(scripts, sinit); U30(scripts, 1); U30(scripts, name); scripts.U8(4); U30(scripts, 0); U30(scripts, i);
        }

        var w = new SwfWriter();
        w.U16(16); w.U16(46);
        void Count(int n) => U30(w, n == 0 ? 0 : n + 1);
        Count(ints.Items.Count); foreach (int v in ints.Items) U30(w, v);
        U30(w, 0); U30(w, 0); // uint, double
        Count(strings.Items.Count);
        foreach (var v in strings.Items) { var b = Encoding.UTF8.GetBytes(v); U30(w, b.Length); w.Bytes(b); }
        Count(spaces.Items.Count); foreach (int v in spaces.Items) { w.U8(0x16); U30(w, v); }
        U30(w, 0); // namespace sets
        Count(names.Items.Count); foreach (var (ns, n) in names.Items) { w.U8(7); U30(w, ns); U30(w, n); }
        U30(w, methods);
        for (int i = 0; i < methods; i++) { U30(w, 0); U30(w, 0); U30(w, 0); w.U8(0); }
        U30(w, 0); // metadata
        U30(w, classes.Count); w.Bytes(instances.Span); w.Bytes(statics.Span);
        U30(w, classes.Count); w.Bytes(scripts.Span);
        U30(w, bodies.Count);
        foreach (var b in bodies)
        {
            U30(w, b.Method); U30(w, b.Stack); U30(w, b.Locals); U30(w, b.InitScope); U30(w, b.MaxScope);
            U30(w, b.Code.Length); w.Bytes(b.Code.Span); U30(w, 0); U30(w, 0);
        }
        return w.Span;
    }
}
