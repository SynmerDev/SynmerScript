namespace SynmerScript.Tests;

public class OperatorTests : Scripts
{
    [Theory]
    [InlineData("", 2, 40)]
    [InlineData("in", 0, 24)]
    public void AdditionWritesIntoLocal(string modifier, int copies, int frameSize)
    {
        var wasm = Build("Vector", $$"""
            public struct V {
                public float X, Y;
                public static V operator +({{modifier}} V a, {{modifier}} V b) =>
                    new V { X = a.X + b.X, Y = a.Y + b.Y };
                public static float Run(float x, float y) {
                    V a = new() { X = x, Y = y };
                    V b = new() { X = y, Y = x };
                    V c = a + b;
                    return c.X * c.Y;
                }
            }
            """, ["V.Run=run"], "--wat");
        var wat = File.ReadAllText(FilePath("Vector.wat"));
        // Three vectors in Run, plus one independent slot for each by-value operand.
        Assert.Equal(copies, wat.Split("(memory.copy").Length - 1);
        Assert.Contains($"(call $ss_push (i32.const {frameSize})", wat);
        Assert.Contains("(memory.fill (local.get $dest)", wat);
        using var vm = new Runtime(wasm);
        Assert.Equal(49f, vm.Call("run", 3f, 4f));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValuesAndWriteback(bool optimize)
    {
        var wasm = Build("Values", """
            using System.Runtime.CompilerServices;
            struct Number {
                public long N;
                public static implicit operator Number(long n) => new() { N = n };
                public static implicit operator int(Number x) => (int)x.N;
                public static explicit operator byte(Number x) => (byte)x.N;
                public static explicit operator checked byte(Number x) => (byte)(x.N + 1);
                public static Number operator -(Number x) { x.N = -x.N; return x; }
                public static Number operator +(Number x, Number y) => x.N + y.N;
                public static Number operator checked +(Number x, Number y) => x.N + y.N + 10;
                public static int operator +(Number x, int y) => (int)x.N + y;
                public static Number operator ++(Number x) { x.N++; return x; }
                public static Number operator --(Number x) { x.N--; return x; }
                public static bool operator <(Number x, Number y) => x.N < y.N;
                public static bool operator >(Number x, Number y) => x.N > y.N;
            }
            [InlineArray(2)] struct Row { Number item; }
            public class Test {
                int trace;
                Number stored = 5;
                int Mark(int digit) { trace = trace * 10 + digit; return digit; }
                Number this[int i] {
                    get { Mark(2); return stored; }
                    set { Mark(4); stored = value; value.N = 99; }
                }
                public static long Run() {
                    Number x = 3, y = 4;
                    Number a = -x + y;
                    checked { x += y; }
                    return a < y ? a.N * 10000 + x.N * 100 + (byte)x * 10 + checked((byte)x) : -1;
                }
                public static long Update() {
                    Test t = new();
                    var sum = t[t.Mark(1)] += t.Mark(3);
                    var old = t[0]++;
                    var next = --t.stored;
                    return t.trace * 1000L + sum.N * 100 + old.N * 10 + next.N;
                }
                public static long Iterate() {
                    Row row = default;
                    row[0] = 3;
                    row[0] *= 2L;
                    row[1] = 8;
                    int sum = 0;
                    foreach (int item in row) sum += item;
                    return sum;
                }
            }
            """, ["Test.Run=run", "Test.Update=update", "Test.Iterate=iterate"], optimize ? [] : ["--no-opt"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(10000L + 1700 + 170 + 18, vm.Call("run"));
        Assert.Equal(123424_888L, vm.Call("update"));
        Assert.Equal(14L, vm.Call("iterate"));
    }

    [Fact]
    public void BorrowedOperandsAndNumericConversions()
    {
        var wasm = Build("Borrow", """
            public struct Digit {
                int n;
                public static implicit operator Digit(in int n) => new() { n = n };
                public static implicit operator byte(Digit x) { int n = x.n; x.n = 0; return (byte)n; }
                public static int operator +(in int a, in Digit b) => a * 10 + b.n;
                public static int operator -(in Digit a, in Digit b) => a.n * 10 + b.n;
                public static int Run(int i) {
                    Digit d = i;
                    int a = i + (d = i = 4);
                    int b = d - (d = 5);
                    i += (d = i = 6);
                    return a * 10000 + b * 100 + i;
                }
                public static int Wrap() {
                    Digit x = 255;
                    Digit old = x++;
                    return old.n * 1000 + x.n;
                }
                public static int Overflow() { Digit x = 255; return checked((++x).n); }
            }
            """, ["Digit.Run=run", "Digit.Wrap=wrap", "Digit.Overflow=overflow"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(44_55_66, vm.Call("run", 2));
        Assert.Equal(255_000, vm.Call("wrap"));
        Assert.Throws<TrapException>(() => vm.Call("overflow"));
    }

    [Fact]
    public void TruthAndShortCircuit()
    {
        var wasm = Build("Logic", """
            public struct Flag {
                int n;
                static int trace;
                static void Mark(int digit) => trace = trace * 10 + digit;
                static Flag Make(int n) { Mark(1); return new() { n = n }; }
                public static bool operator true(Flag x) { Mark(2); return x.n++ > 0; }
                public static bool operator false(Flag x) { Mark(3); return x.n++ == 0; }
                public static Flag operator &(Flag x, Flag y) { Mark(4); x.n += y.n; return x; }
                public static Flag operator |(Flag x, Flag y) { Mark(5); x.n += y.n; return x; }
                public static int Run(int n, bool and) {
                    trace = 0;
                    Flag result = and ? Make(n) && Make(2) : Make(n) || Make(2);
                    if (result) return trace * 10 + result.n;
                    return -trace;
                }
            }
            """, ["Flag.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(-132, vm.Call("run", 0, 1));
        Assert.Equal(13142_3, vm.Call("run", 1, 1));
        Assert.Equal(122_1, vm.Call("run", 1, 0));
        Assert.Equal(12152_2, vm.Call("run", 0, 0));
    }

    [Fact]
    public void EqualityAndCoalescing()
    {
        var wasm = Build("References", """
            public class Base {
                public static bool operator true(Base? x) => x is not null;
                public static bool operator false(Base? x) => x is null;
            }
            public class Token : Base {
                int n;
                static int calls;
                public static Token? operator &(Token? a, Token? b) => b;
                public static bool operator ==(Token? a, Token? b) {
                    if (a is null || b is null) return false;
                    return a.n == b.n;
                }
                public static bool operator !=(Token? a, Token? b) => !(a == b);
                public static implicit operator int(Token a) { calls++; return a.n; }
                void Count() => calls++;
                public static long Run() {
                    Token? a = new() { n = 7 };
                    Token? b = null;
                    if (a != new Token { n = 7 } || b == null) return -1;
                    if (b && a) return -2;
                    if (b is { }) return -3;
                    b?.Count();
                    long x = a ?? 10L;
                    long y = b ?? 20L;
                    return x * 1000 + y * 10 + calls;
                }
            }
            """, ["Token.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(7_20_1L, vm.Call("run"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenericOperatorsAcrossModules(bool publish)
    {
        var lib = Build("Library", """
            public struct Box<T> {
                public T Item;
                public int Count;
                public static implicit operator Box<T>(T x) => new() { Item = x, Count = 1 };
                public static explicit operator int(Box<T> x) => x.Count;
                public static explicit operator long(Box<T> x) => 10L + x.Count;
                public static Box<T> operator +(Box<T> a, in Box<T> b) {
                    a.Count += b.Count;
                    return a;
                }
            }
            """, [], publish ? ["--library", "--publish-source"] : ["--library", "--instantiate", "Box<double>"]);
        var app = Build("App", """
            public class App {
                static Box<T> Add<T>(T x) { Box<T> b = x; return b + b; }
                static Box<T> Choose<T>(T x, Box<T> fallback) => x ?? fallback;
                public static long Run() {
                    var sum = Add(3.5);
                    var zero = Choose(0.0, sum);
                    return sum.Item == 3.5 && zero.Item == 0.0 ? (int)sum * 100 + (long)sum : -1;
                }
            }
            """, ["App.Run=run"], "--reference", FilePath("Library.ref.dll"));
        using var vm = new Runtime(app, [lib]);
        Assert.Equal(2_12L, vm.Call("run"));
    }
}
