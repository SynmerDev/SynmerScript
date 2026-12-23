namespace SynmerScript.Tests;

public class ExecutionTests : Scripts
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutoProperties(bool optimize)
    {
        var wasm = Build("Properties", """
            public readonly struct Pair {
                public int X { get; }
                public int Y { get; init; } = 7;
                public Pair(int x) => X = x;
            }
            public class Box {
                static int Step { get; set; } = 1;
                int first = Step++;
                public int Id { get; } = Step++;
                int last = Step++;
                public required Pair Value { get; init; }
                public int Count { get; private set; }
                public Box() : this(4) { Count++; }
                Box(int n) { Id += n; Count = Step++; }
                public static int Run() {
                    var box = new Box { Value = new Pair(8) };
                    var copy = box.Value with { Y = 9 };
                    if (copy.X != 8 || copy.Y != 9 || box.Value.Y != 7 || default(Pair).Y != 0) return -1;
                    return box.first * 1000 + box.Id * 100 + box.last * 10 + box.Count;
                }
            }
            """, ["Box.Run=run"], optimize ? [] : ["--no-opt"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(1635, vm.Call("run"));
        Assert.Equal(6079, vm.Call("run"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ForwardStructResults(bool optimize)
    {
        string[] options = optimize ? ["--wat"] : ["--wat", "--no-opt"];
        var library = Build("Values", """
            public struct Pair {
                public int X, Y;
                public Pair() { X = 1; Y = 2; }
                public Pair(int x) { X = x; Y = x + 1; }
                public static implicit operator Pair(int x) => new(x);
                public static Pair operator -(in Pair p) => new(-p.X);
            }
            public interface IFactory { Pair Item { get; } }
            public class Factory : IFactory {
                static T Make<T>() where T : new() => new T();
                public Pair Item => Make<Pair>();
                public virtual Pair Get(int n) => n == 0 ? default(Pair) : n;
            }
            """, [], ["--library", .. options]);
        var app = Build("Client", """
            public class Client {
                static Pair Choose(Factory f, int n) => n switch {
                    0 => ((IFactory)f).Item,
                    1 => f.Get(4) with { Y = 6 },
                    _ => f.Get(0)
                };
                public static int Run(int n) {
                    Pair a = Choose(new Factory(), n);
                    Pair b;
                    b = -a;
                    return a.X * 100 + a.Y * 10 + b.Y;
                }
            }
            """, ["Client.Run=run"], ["--reference", FilePath("Values.ref.dll"), .. options]);
        Assert.DoesNotContain("memory.copy", File.ReadAllText(FilePath("Values.wat")));
        Assert.DoesNotContain("memory.copy", File.ReadAllText(FilePath("Client.wat")));
        using var vm = new Runtime(app, [library]);
        Assert.Equal(120, vm.Call("run", 0));
        Assert.Equal(457, vm.Call("run", 1));
        Assert.Equal(1, vm.Call("run", 2));
    }

    [Fact]
    public void StructDestinationCannotOverwriteInputs()
    {
        var wasm = Build("Aliases", """
            using System;
            using System.Runtime.CompilerServices;
            [InlineArray(2)] struct Row { int first; }
            struct Grid {
                public Row Data;
                public Grid(Span<int> view) {
                    Data = default;
                    Data[0] = view[1];
                    Data[1] = view[0];
                }
            }
            struct Pair {
                public int X, Y;
                public Pair Swap() => new() { X = Y, Y = X };
            }
            public class Test {
                static Pair Flip(in Pair p) => new() { X = p.Y, Y = p.X };
                static Pair shared;
                static Pair Snapshot() => new() { X = shared.Y, Y = shared.X };
                static Grid Read(Span<int> view) => new(view);
                static void Change(Pair p) => p.X = 99;
                public static int Run() {
                    Pair p = new() { X = 2, Y = 3 };
                    p = Flip(in p);
                    if (p.X != 3 || p.Y != 2) return -1;
                    p = p.Swap();
                    if (p.X != 2 || p.Y != 3) return -2;
                    p = new Pair { X = p.Y, Y = p.X };
                    Change(shared = p);
                    shared = Snapshot();
                    return shared.X * 10 + shared.Y;
                }
                public static int Alias() {
                    Grid g = default;
                    g.Data[0] = 4;
                    g.Data[1] = 5;
                    Span<int> view = g.Data;
                    g = Read(view);
                    return g.Data[0] * 10 + g.Data[1];
                }
            }
            """, ["Test.Run=run", "Test.Alias=alias"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(23, vm.Call("run"));
        Assert.Equal(54, vm.Call("alias"));
    }

    const string Calls = """
        public struct Count {
            public int X;
            public Count(int x) => X = x;
            public void Bump() => X++;
            public readonly int Read() => X;
        }
        public readonly struct Token {
            public readonly int Id;
            public Token(int id) => Id = id;
        }
        public struct Pair {
            public Count Value;
            public Box? Link;
            public Pair Change(int v) {
                Pair next = this;
                next.Value.X = v;
                return next;
            }
        }
        public sealed class Box {
            public int Value = Mark(2);
            public required int Id;
            static int log;
            static int Mark(int n) { log = 10 * log + n; return n; }
            public Box(int n) { Mark(3); this.Value += n; }
            public Box() {}
            public int P {
                get { Mark(6); return Value; }
                set { Mark(7); Value = value; }
            }
            public Count Copy { set { value.X = 99; Value = value.X; } }
            Box Receiver() { Mark(5); return this; }
            int Pack(int a, int b, int c = 8) => a * 100 + b * 10 + c;
            public static int Init() {
                log = 0;
                var b = new Box(Mark(1)) { Id = Mark(4), P = Mark(5) };
                return log * 100 + b.Id * 10 + b.Value;
            }
            public static int Named() {
                var b = new Box { Id = 0 };
                log = 0;
                var args = b.Receiver().Pack(b: Mark(1), a: Mark(2));
                return log * 1000 + args;
            }
            public static int Property() {
                var b = new Box { Id = 0 };
                log = 0;
                int old = b.Receiver().P++;
                return log * 100 + old * 10 + b.Value;
            }
            public static int Setter() {
                var b = new Box { Id = 0 };
                var result = b.Copy = new Count(3);
                return result.Read() * 100 + b.Value;
            }
            static int ByRef(scoped ref int a, ref int b, in int extra, out int saved) {
                a += extra;
                saved = b;
                return ++b;
            }
            static void Write(out int x) => x = 6;
            static void TryMutate(in Count arg) => arg.Bump();
            public static int Borrow() {
                int n = 1;
                int r = ByRef(ref n, ref n, n + 2, out var saved);
                Write(out int x);
                Write(out _);
                Count c = new Count(7);
                TryMutate(in c);
                c.Bump();
                return n * 10000 + r * 1000 + saved * 100 + x * 10 + c.Read();
            }
            static void Mutate(Pair p) {
                p.Value.X = 9;
                if (p.Link != null) p.Link.Id = 4;
            }
            public static int Shallow() {
                Pair p = default;
                p.Link = new Box { Id = 1 };
                p.Value.X = 2;
                Pair next = p.Change(3);
                Mutate(next);
                if (p.Link == null || next.Link != p.Link) return -1;
                return p.Value.X * 100 + next.Value.X * 10 + p.Link.Id;
            }
            static int F(int n) => n < 2 ? 1 : n * F(n - 1);
            static int F(Token t) => F(t.Id);
            public static int Overload() {
                int zero = new();
                Count other = new Count();
                return F(new Token(5)) + zero + other.X + default(Count).X;
            }
        }
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CallsAndCopies(bool optimize)
    {
        string[] names = ["Init", "Named", "Property", "Setter", "Borrow", "Shallow", "Overload"];
        var wasm = Build("Calls", Calls, names.Select(n => $"Box.{n}={n}").ToArray(),
            optimize ? ["--wat"] : ["--wat", "--no-opt"]);
        using var vm = new Runtime(wasm);
        // Leading digits record evaluation order, followed by the values observed by the caller.
        Assert.Equal(123457_4_5, vm.Call("Init"));
        Assert.Equal(512_218, vm.Call("Named"));
        Assert.Equal(567_2_3, vm.Call("Property"));
        Assert.Equal(3_99, vm.Call("Setter"));
        Assert.Equal(5_5_4_6_8, vm.Call("Borrow"));
        Assert.Equal(2_3_4, vm.Call("Shallow"));
        Assert.Equal(120, vm.Call("Overload"));
        var wat = File.ReadAllText(FilePath("Calls.wat"));
        Assert.Contains("(param $this i32) (param $dest i32) (param $p0 i32)", wat);
        Assert.Contains("(memory.copy", wat);
        Assert.Contains("(memory.fill", wat);
    }

    [Fact]
    public void ConstructorCopiesOtherReadonlyFields()
    {
        var wasm = Build("Readonly", """
            struct Counter { public int N; public void Inc() => N++; }
            public class C {
                readonly Counter field;
                static readonly Counter shared;
                C() {}
                C(C other) { other.field.Inc(); shared.Inc(); }
                public static int Run() {
                    var other = new C();
                    _ = new C(other);
                    return other.field.N * 10 + shared.N;
                }
            }
            """, ["C.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(0, vm.Call("run"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadonlyFieldReceiversDuringInitialization(bool optimize)
    {
        var wasm = Build("Receivers", """
            struct Counter {
                public int N;
                public void Add(int n) => N += n;
            }
            struct Pair { public Counter Mutable; public readonly Counter Fixed; }
            class Parent { protected readonly Counter inherited; }
            class Child<T> : Parent {
                readonly Pair pair;
                public Child() {
                    pair.Mutable.Add(1);
                    pair.Fixed.Add(2);
                    var alias = this;
                    alias.pair.Mutable.Add(4);
                    inherited.Add(8);
                }
                public int Extra { init { this.pair.Mutable.Add(value); base.inherited.Add(16); } }
                public int Read() {
                    pair.Mutable.Add(32);
                    return pair.Mutable.N + pair.Fixed.N + inherited.N;
                }
            }
            readonly struct Token {
                readonly Counter counter;
                public Token(int n) { counter = default; this.counter.Add(n); }
                public int Extra { init => counter.Add(value); }
                public int Read() => counter.N;
            }
            public class Test {
                public static int Class() => new Child<int> { Extra = 64 }.Read();
                public static int Struct() => new Token(2) { Extra = 3 }.Read();
            }
            """, ["Test.Class=class", "Test.Struct=struct"], optimize ? [] : ["--no-opt"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(65, vm.Call("class"));
        Assert.Equal(5, vm.Call("struct"));
    }

    [Fact]
    public void BranchesAndLoops()
    {
        var wasm = Build("Flow", """
            enum Choice { Skip, Add, More }
            public static class Flow {
                static int calls;
                static bool Hit() { calls++; return true; }
                public static int Logic(bool b, int zero) {
                    calls = 0;
                    if (b && Hit()) calls += 10;
                    if (!b || Hit()) calls += 20;
                    _ = true | Hit();
                    _ = false & Hit();
                    return b ? calls : 1 / zero + calls;
                }
                public static int Loop(int n) {
                    int sum = 0, count = 0;
                    for (int i = 0; i < n; ++i) {
                        switch ((Choice)count++) {
                            case Choice.Skip: continue;
                            case Choice.Add: case Choice.More: sum += i; break;
                            default: sum += 10; break;
                        }
                        sum++;
                    }
                    int k = 0;
                    do { if (++k < 3) continue; sum += 100; } while (k < 2);
                    while (k < 4) { if (k == 3) break; k++; }
                    if (k == 3) ; else sum = -1;
                    switch (n) { case -1: sum = -2; break; }
                    return sum * 10 + count;
                }
            }
            """, ["Flow.Logic=logic", "Flow.Loop=loop"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(34, vm.Call("logic", 1, 0));
        Assert.Equal(23, vm.Call("logic", 0, 1));
        Assert.Equal(164, vm.Call("loop", 4));
        Assert.Equal(-20, vm.Call("loop", -1));
        Assert.Throws<TrapException>(() => vm.Call("logic", 0, 0));
    }

    const string Views = """
        using System;
        using System.Runtime.CompilerServices;
        struct Cell { public int Value; public byte Tag; }
        [InlineArray(3)] struct Row { Cell item; }
        public static class Buffer {
            static Row shared;
            static int Sum(scoped ReadOnlySpan<Cell> cells) {
                int total = 0;
                foreach (var cell in cells) { total += cell.Value; cells = default; }
                return total;
            }
            public static int Run() {
                Row a = default;
                int i = 0;
                a[i++].Value += 2;
                Row copy = a;
                Span<Cell> view = a;
                Span<Cell> alias = view;
                alias[i++].Value = 3;
                var saved = view[0];
                saved.Value = 7;
                shared = a;
                ReadOnlySpan<Cell> read = shared;
                view[0].Value++;
                return i * 100000 + view.Length * 10000 + copy[0].Value * 1000 +
                    Sum(view) * 100 + Sum(read) * 10 + saved.Value + Sum(default);
            }
            public static int Index(int i, bool view) {
                Span<Cell> s = shared;
                return view ? s[i].Value : shared[i].Value;
            }
        }
        """;

    [Theory]
    [InlineData(false, -1)]
    [InlineData(false, 3)]
    [InlineData(true, -1)]
    [InlineData(true, 3)]
    public void ViewsAndBounds(bool view, int index)
    {
        var wasm = Build("Views", Views, ["Buffer.Run=run", "Buffer.Index=index"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(232657, vm.Call("run"));
        int mode = view ? 1 : 0;
        Assert.Equal(2, vm.Call("index", 0, mode));
        Assert.Equal(0, vm.Call("index", 2, mode));
        Assert.Throws<TrapException>(() => vm.Call("index", index, mode));
    }

    [Theory]
    [InlineData("C.M", "exactly one public method")]
    [InlineData("C.Hidden", "exactly one public method")]
    [InlineData("C.field", "exactly one public method")]
    [InlineData("C.get_P", "exactly one public method")]
    [InlineData("C.Ok=", "Invalid or duplicate export")]
    [InlineData("C.Ok=link_fake", "Invalid or duplicate export")]
    [InlineData("C.Ok=taken", "Invalid or duplicate export")]
    [InlineData("C.ByRef", "Host entries accept")]
    [InlineData("C.Value", "Host entries accept")]
    [InlineData("C.View", "Host entries accept")]
    [InlineData("S.Read", "Host entries accept")]
    [InlineData("S.new", "Host entries accept")]
    public void InvalidExports(string export, string reason)
    {
        var src = Source("Exports", """
            public struct S { public S(int n) {} public int Read() => 1; }
            public class C {
                public int field;
                public int P => field;
                public void M() {}
                public void M(int i) {}
                void Hidden() {}
                public static void Ok() {}
                public static void ByRef(ref int i) {}
                public static S Value() => default;
                public static int View(System.Span<int> s) => s.Length;
            }
            """);
        Compile(src, "--export", "C.Ok=taken", "--export", export).Failure(reason);
    }
}
