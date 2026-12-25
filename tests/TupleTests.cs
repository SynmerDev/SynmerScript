namespace SynmerScript.Tests;

public class TupleTests : Scripts
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ValuesAndConversions(bool optimize)
    {
        var wasm = Build("Tuples", """
            using System;
            using System.Runtime.CompilerServices;
            enum Kind : byte { First, Second }
            struct Point { public int X; }
            [InlineArray(2)] struct Rows { (int, Point) row; }
            public static class M {
                static int calls;
                static (byte Tag, (long Count, float Weight) Data) initial = (5, (4000000000L, 1.5f));
                public static double Initial() => initial.Tag + initial.Data.Count + (double)initial.Data.Weight;
                static int Next() => ++calls;
                static void Add(ref int x) => x += 10;
                static (T Data, Kind Tag, (int X, int Y) Pair) Make<T>(T data) =>
                    (data, Kind.Second, (Next(), Next()));
                public static int Copy() {
                    var t = Make(new Point { X = 3 });
                    var copy = t;
                    Add(ref copy.Item1.X);
                    copy.Pair = (copy.Pair.Y, copy.Pair.X);
                    Rows rows = default;
                    rows[1] = (copy.Pair.Item1, copy.Data);
                    return t.Data.X * 10000 + (int)t.Tag * 1000 + t.Pair.X * 100 +
                        rows[1].Item1 * 10 + rows[1].Item2.X;
                }
                public static int Long() {
                    var t = (1, 2, 3, 4, 5, 6, 7, 8L, Last: new Point { X = 9 });
                    t.Item8++;
                    t.Last.X += 2;
                    return (int)t.Item8 * 100 + t.Item9.X;
                }
                public static int Construct() {
                    calls = 0;
                    var x = new ValueTuple<int, long>(item2: Next(), item1: Next());
                    var y = x with { Item2 = 7 };
                    return x.Item1 * 100 + (int)x.Item2 * 10 + (int)y.Item2;
                }
                static (long N, (double X, int Y) P) Widen((int, (float, short)) value) => value;
                public static double Convert(int n) {
                    var wide = Widen((n, (0.5f, -1)));
                    var small = checked(((byte, (float, short)))wide);
                    return small.Item1 + small.Item2.Item1 + small.Item2.Item2;
                }
                public static int Capture() {
                    (int A, int B) t = default;
                    Func<int> next = () => ++t.A;
                    t = (next(), next());
                    return t.A * 10 + t.B;
                }
            }
            """, ["M.Initial=initial", "M.Copy=copy", "M.Long=long", "M.Construct=ctor", "M.Convert=convert", "M.Capture=capture"],
            optimize ? [] : ["--no-opt"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(4000000006.5, vm.Call("initial"));
        Assert.Equal(31133, vm.Call("copy"));
        Assert.Equal(911, vm.Call("long"));
        Assert.Equal(217, vm.Call("ctor"));
        Assert.Equal(12, vm.Call("capture"));
        Assert.Equal(41.5, vm.Call("convert", 42));
        Assert.Throws<TrapException>(() => vm.Call("convert", 256));
    }

    [Fact]
    public void ComparisonOrder()
    {
        var wasm = Build("Comparison", """
            using System;
            class Node {}
            struct V {
                public static int Calls;
                public static implicit operator int(V v) { Calls++; return 1; }
                public static explicit operator short(V v) => 2;
                public static explicit operator checked short(V v) => 3;
                public static bool operator ==(int x, V y) => x == 7;
                public static bool operator !=(int x, V y) => x != 7;
                public static bool operator ==((int, int) x, V y) => x.Item2 == 9;
                public static bool operator !=((int, int) x, V y) => x.Item2 != 9;
            }
            public static class M {
                static int order;
                static int Mark(int n) { order = order * 10 + n; return n; }
                public static int Order() {
                    if ((Mark(1), Mark(2)) == (Mark(3), Mark(4))) return -1;
                    var t = (0, new V());
                    if (t == (1, 1) || (0, new V()) == (1, 1) || V.Calls != 0) return -2;
                    (long, int) converted = t;
                    if (V.Calls != 1 || converted != (0, 1)) return -3;
                    if (checked(((int, short))t).Item2 != 3 || ((int, short))t != (0, 2)) return -4;
                    return order;
                }
                public static bool Equal() {
                    var n = new Node();
                    Func<int> f = () => 0;
                    var t = (n, (f, 2));
                    return t == (n, (f, 2L)) && t != (null, (f, 2)) &&
                        (7, 0) == (new V(), 0) && ((1, 9), 0) == (new V(), 0) &&
                        (float.NaN, 2) != (float.NaN, 2);
                }
            }
            """, ["M.Order=order", "M.Equal=equal"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(1234, vm.Call("order"));
        Assert.Equal(1, vm.Call("equal"));
    }

    [Fact]
    public void LayoutAndModuleIdentity()
    {
        var lib = Build("Lib", """
            public class Item { public int Value; }
            public struct Data {
                public byte Mark;
                public (short Code, long Count, (byte Flag, Item? Owner) Info) State;
                public int Tail;
            }
            public static class Factory {
                public static (int Key, Item Value) Make() => (7, new Item { Value = 9 });
            }
            """, [], "--library");
        var layout = Manifest(lib).GetProperty("types").EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == "Data").GetProperty("layout");
        Assert.Equal(40, layout.GetProperty("size").GetInt32());
        Assert.Equal(8, layout.GetProperty("alignment").GetInt32());
        Assert.Equal([0, 8, 32], layout.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("offset").GetInt32()));
        Assert.Equal(28, Assert.Single(layout.GetProperty("references").EnumerateArray()).GetInt32());
        var app = Build("Consumer", """
            static class Cache<T> { public static T Last = default!; }
            public static class M {
                public static int Run() {
                    Cache<(int A, Item B)>.Last = Factory.Make();
                    var t = Cache<(int, Item)>.Last;
                    Data d = default;
                    d.State = (1, t.Item1, (2, t.Item2));
                    return (int)d.State.Count * 10 + d.State.Info.Owner!.Value;
                }
            }
            """, ["M.Run=run"], "--reference", FilePath("Lib.ref.dll"));
        using var vm = new Runtime(app, [lib]);
        Assert.Equal(79, vm.Call("run"));
    }
}
