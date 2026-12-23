namespace SynmerScript.Tests;

public class StaticInterfaceTests : Scripts
{
    [Fact]
    public void StaticConstraintsOnClosedTypes()
    {
        var wasm = Build("Local", """
            interface IState {
                static abstract int N { get; set; }
                static abstract U Id<U>(U x);
            }
            interface IValue<T> : IState where T : IValue<T> {
                static abstract T Make(int x);
                static abstract T Make(long x);
                static abstract T operator +(in T a, in T b);
                static abstract T operator checked +(in T a, in T b);
                static abstract T operator -(T x);
                static abstract T operator ++(T x);
                static abstract explicit operator int(T x);
                static abstract explicit operator checked int(T x);
            }
            struct Value<K> : IValue<Value<K>> {
                static int n;
                int x;
                public static int N { get => n; set => n = value; }
                static U IState.Id<U>(U x) => x;
                public static Value<K> Make(int x) => new() { x = x };
                public static Value<K> Make(long x) => Make(10 + (int)x);
                public static Value<K> operator +(in Value<K> a, in Value<K> b) => Make(a.x + b.x);
                public static Value<K> operator checked +(in Value<K> a, in Value<K> b) => Make(a.x + b.x + 10);
                public static Value<K> operator -(Value<K> a) => Make(-a.x);
                public static Value<K> operator ++(Value<K> a) => Make(a.x + 1);
                public static explicit operator int(Value<K> a) => a.x;
                public static explicit operator checked int(Value<K> a) => a.x + 1;
            }
            static class Algo<T> where T : IValue<T> {
                public static long Run() {
                    T.N += 2;
                    T a = T.Make(T.N);
                    T b = T.Make(1L);
                    a += b;
                    T old = a++;
                    T c = checked(a + b);
                    return T.Id((long)(int)old * 100 + checked((int)c)) + (int)(-b);
                }
            }
            public class Entry {
                public static long Run(bool other) => other ? Algo<Value<int>>.Run() : Algo<Value<long>>.Run();
            }
            """, ["Entry.Run=run"], "--wat");
        var wat = File.ReadAllText(FilePath("Local.wat"));
        Assert.DoesNotContain("call_indirect", wat);
        Assert.DoesNotContain("ss_interface", wat);
        using var vm = new Runtime(wasm);
        Assert.Equal(1325L, vm.Call("run", 0));
        Assert.Equal(1527L, vm.Call("run", 0));
        Assert.Equal(1325L, vm.Call("run", 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitImplementationsAcrossModules(bool publish)
    {
        var api = Build("Contracts", """
            public interface INumber<T> where T : INumber<T> {
                static abstract T Make(int n);
                static abstract U Echo<U>(U value);
                static abstract T Current { get; set; }
                static abstract T operator +(in T a, in T b);
                static abstract implicit operator T(int n);
                static abstract explicit operator int(T x);
                static abstract explicit operator long(T x);
            }
            """, [], "--library");
        string[] contract = ["--reference", FilePath("Contracts.ref.dll")];
        var numbers = Build("Numbers", """
            public struct N : INumber<N> {
                int n;
                static N saved;
                static N INumber<N>.Make(int n) => new() { n = n };
                static U INumber<N>.Echo<U>(U value) => value;
                static N INumber<N>.Current { get => saved; set => saved = value; }
                static N INumber<N>.operator +(in N a, in N b) => new() { n = a.n + b.n };
                static implicit INumber<N>.operator N(int n) => new() { n = 10 + n };
                static explicit INumber<N>.operator int(N x) => x.n;
                static explicit INumber<N>.operator long(N x) => x.n + 100L;
                static long Echo<T>(long n) where T : INumber<T> => T.Echo(n);
                public static long Read() => Echo<N>(saved.n);
            }
            """, ["N.Read=read"], ["--library", .. contract]);
        string[] impl = ["--reference", FilePath("Numbers.ref.dll")];
        string[] mode = publish ? ["--publish-source"] : [.. impl, "--instantiate", "Algo.Sum<N>"];
        var algo = Build("Algorithms", """
            public static class Algo {
                public static long Sum<T>() where T : INumber<T> {
                    T a = 2;
                    if (a is not INumber<T>) return -1;
                    T.Current = T.Make(3);
                    T.Current += a;
                    T b = T.Current;
                    return T.Echo((int)b * 1000L + (long)b);
                }
            }
            """, [], ["--library", .. contract, .. mode]);
        var app = Build("Client", "public class App { public static long Run() => Algo.Sum<N>(); }",
            ["App.Run=run"], [.. contract, .. impl, "--reference", FilePath("Algorithms.ref.dll"), "--wat"]);
        Assert.DoesNotContain("call_indirect", File.ReadAllText(FilePath("Client.wat")));
        using var vm = new Runtime(app, [numbers, algo, api]);
        Assert.Equal(15_115L, vm.Call("run"));
        Assert.Equal(15L, vm.CallModule("Numbers", "read"));
    }

    [Fact]
    public void InOperatorForwardsResult()
    {
        var wasm = Build("Vector", """
            interface IAdd<T> where T : IAdd<T> {
                static abstract T operator +(in T a, in T b);
            }
            public struct V : IAdd<V> {
                long x, y;
                public static V operator +(in V a, in V b) => new() { x = a.x + b.x, y = a.y + b.y };
                static T Add<T>(in T a, in T b) where T : struct, IAdd<T> => a + b;
                public static long Run(long x, long y) {
                    V a = new() { x = x };
                    V b = new() { y = y };
                    V c = Add(in a, in b);
                    return c.x * c.y;
                }
            }
            """, ["V.Run=run"], "--no-opt", "--wat");
        var wat = File.ReadAllText(FilePath("Vector.wat"));
        Assert.DoesNotContain("memory.copy", wat);
        Assert.DoesNotContain("call_indirect", wat);
        using var vm = new Runtime(wasm);
        Assert.Equal(42L, vm.Call("run", 6L, 7L));
    }

    [Fact]
    public void ConditionalOperatorsShortCircuit()
    {
        var wasm = Build("Flags", """
            interface IFlag<T> where T : IFlag<T> {
                static abstract bool operator true(T x);
                static abstract bool operator false(T x);
                static abstract T operator &(T a, T b);
                static abstract T operator |(T a, T b);
            }
            public struct Flag : IFlag<Flag> {
                bool value;
                static int calls;
                static bool IFlag<Flag>.operator true(Flag x) => x.value;
                static bool IFlag<Flag>.operator false(Flag x) => !x.value;
                static Flag IFlag<Flag>.operator &(Flag a, Flag b) => b;
                static Flag IFlag<Flag>.operator |(Flag a, Flag b) => b;
                static T Tick<T>(T x) { calls++; return x; }
                static int Test<T>(T yes, T no) where T : IFlag<T> {
                    calls = 0;
                    T a = no && Tick(yes);
                    T b = yes || Tick(no);
                    T c = yes && Tick(yes);
                    T d = no || Tick(yes);
                    if (a) return -1;
                    if (b && c && d) return calls;
                    return -2;
                }
                public static int Run() => Test(new Flag { value = true }, default(Flag));
            }
            """, ["Flag.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(2, vm.Call("run"));
    }

    [Fact]
    public void CompoundAndIncrementThroughConversions()
    {
        var wasm = Build("Conversions", """
            interface IInt<T> where T : IInt<T> {
                static abstract implicit operator int(T value);
                static abstract implicit operator T(int value);
            }
            public struct Number : IInt<Number> {
                int n;
                static implicit IInt<Number>.operator int(Number x) => x.n;
                static implicit IInt<Number>.operator Number(int x) => new() { n = x };
                static int Apply<T>(T value) where T : IInt<T> {
                    value *= 3;
                    int before = value++;
                    return before * 10 + (int)value;
                }
                public static int Run() => Apply(new Number { n = 2 });
            }
            """, ["Number.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(67, vm.Call("run"));
    }

    [Fact]
    public void TypeTestNeedsNoBoxing()
    {
        var wasm = Build("Match", """
            interface I { static abstract int Read(); }
            struct S : I { public static int Read() => 1; }
            public class Entry {
                static bool Implements<T>(T x) => x is I;
                public static bool Run() => Implements(default(S)) && !Implements(0);
            }
            """, ["Entry.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(1, vm.Call("run"));
    }

    [Fact]
    public void AbstractMemberCannotBeHostEntry()
    {
        var path = Source("Abstract", "public interface I { static abstract int Read(); }");
        Compile(path, "--export", "I.Read").Failure("exactly one public method");
    }

    [Fact]
    public void ClassConstraintPreservesInterfaceIdentity()
    {
        var wasm = Build("Factory", """
            interface IFactory<T> where T : class, IFactory<T> {
                static abstract T Create(int n = 42);
                static abstract T? Current { get; set; }
            }
            public class Item : IFactory<Item> {
                int n;
                static Item? current;
                public static Item Create(int value) => new() { n = value };
                public static Item? Current { get => current; set => current = value; }
                static T Get<T>() where T : class, IFactory<T> => T.Current ??= T.Create();
                public static int Run() {
                    IFactory<Item> a = Get<Item>();
                    return a is Item item && item == Get<Item>() ? item.n : -1;
                }
            }
            """, ["Item.Run=run"]);
        var contract = Manifest(wasm).GetProperty("types").EnumerateArray().Single(t => t.GetProperty("kind").GetString() == "interface");
        Assert.Empty(contract.GetProperty("interfaceMethods").EnumerateArray());
        using var vm = new Runtime(wasm);
        Assert.Equal(42, vm.Call("run"));
    }

    [Fact]
    public void MixedInterfaceKeepsInstanceSlots()
    {
        var lib = Build("Base", """
            public interface I {
                static abstract int Value { get; }
                int Read();
                static abstract int Change(int n);
            }
            public class Parent : I {
                static int I.Value => 7;
                public virtual int Read() => 2;
                public static int Change(int n) => n + 1;
            }
            """, [], "--library");
        var contract = Manifest(lib).GetProperty("types").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "I");
        Assert.Single(contract.GetProperty("interfaceMethods").EnumerateArray());
        var app = Build("Child", """
            public class Child : Parent {
                public override int Read() => 3;
                public new static int Change(int n) => -1;
                static int Compute<T>(T x) where T : class, I => T.Change(T.Value) * 10 + x.Read();
                public static int Run() => Compute(new Child());
            }
            """, ["Child.Run=run"], "--reference", FilePath("Base.ref.dll"));
        using var vm = new Runtime(app, [lib]);
        Assert.Equal(83, vm.Call("run"));
    }
}
