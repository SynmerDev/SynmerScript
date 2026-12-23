namespace SynmerScript.Tests;

public class GenericTests : Scripts
{
    const string Library = """
        namespace Api;
        public class Root { }
        public interface IValue<T> { T Read(); }
        public class Box<T> : Root, IValue<T> {
            public static int Count = 2;
            public static Box<T>? Last;
            T item;
            public Box(T value) { item = value; Last = this; Count++; }
            public T Item { get => item; set => item = value; }
            public virtual T Read() => item;
            public U Pick<U>(U fallback) => fallback;
        }
        public static class Util {
            public static T Id<T>(T value) => value;
            public static T Read<T>(IValue<T> value) => value.Read();
        }
        """;

    [Fact]
    public void SpecializeTypesAndInferredMethods()
    {
        var wasm = Build("Local", Library + """

            public struct Pair<T> {
                public T X;
                public T Y;
                public Pair(T x, T y) { X = x; Y = y; }
                public T First() => Util.Id(X);
            }
            public class Value { public int N = 7; }
            public static class Test {
                static T Make<T>() where T : new() => new T();
                static T Pass<T>(T x) => Util.Id<T>(x);
                static void Swap<T>(ref T x, ref T y) where T : struct { T tmp = y; y = x; x = tmp; }
                public static long Run() {
                    var a = new Pair<long>(9000000000L, 10);
                    Swap(ref a.X, ref a.Y);
                    var b = new Box<Pair<long>>(Pass(a));
                    var c = new Box<Value>(Make<Value>());
                    c.Item = Pass(c.Read());
                    return b.Read().First() + Util.Read(b).Y + c.Pick(c.Item).N;
                }
            }
            """, ["Api.Test.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(4, vm.Manifest.GetProperty("abi").GetInt32());
        Assert.Equal(9000000017L, vm.Call("run"));
        Assert.Single(vm.Manifest.GetProperty("types").EnumerateArray(),
            t => t.GetProperty("name").GetString() == "Api.Pair<System.Int64>");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OptionalValues(bool published)
    {
        string optional = Path.Combine(AppContext.BaseDirectory, "stdlib", "Optional.cs");
        string[] options = [optional];
        if (published)
        {
            Compile(optional, "--library", "--publish-source", "-o", FilePath("Std.wasm")).Success();
            options = ["--reference", FilePath("Std.ref.dll")];
        }
        var app = Build("Scores", """
            using SynmerScript;
            struct Score { public int Points; }
            public static class Scores {
                static int calls;
                static int Fallback() { calls++; return 9; }
                public static int Read(bool played) {
                    Optional<int> score = played ? new Optional<int>(0) : default;
                    calls = 0;
                    int result = score.ValueOr(Fallback());
                    return calls * 100 + (score.HasValue ? 10 : 0) + result;
                }
                public static int Copy() {
                    Score score = new() { Points = 4 };
                    var item = new Optional<Score>(score);
                    score.Points = 8;
                    if (!item.TryGetValue(out var copy)) return -1;
                    copy.Points++;
                    return item.Value.Points * 10 + copy.Points;
                }
                public static int Clear() {
                    Optional<int> score = new(7);
                    score = default;
                    int result = 42;
                    return score.TryGetValue(out result) ? -1 : result;
                }
                public static int Empty() => default(Optional<int>).Value;
            }
            """, ["Scores.Read=read", "Scores.Copy=copy", "Scores.Clear=clear", "Scores.Empty=empty"], options);
        Compile([Source("Invalid", "class C { SynmerScript.Optional<C> item; }"), .. options]).Failure("CS0453");
        using var vm = new Runtime(app, published ? [FilePath("Std.wasm")] : []);
        Assert.Equal(1_0_9, vm.Call("read", 0));
        Assert.Equal(1_1_0, vm.Call("read", 1));
        Assert.Equal(4_5, vm.Call("copy"));
        Assert.Equal(0, vm.Call("clear"));
        Assert.Throws<TrapException>(() => vm.Call("empty"));
    }

    [Fact]
    public void ClosedExportsWithoutSources()
    {
        var core = Build("Core", Library, ["Api.Util.Id<long>=id"], "--library", "--instantiate", "Api.Box<int>",
            "--instantiate", "Api.Util.Id<long>", "--instantiate", "Api.Box<int>.Pick<long>");
        Assert.False(File.Exists(FilePath("Core.sources.json")));
        var app = Build("Client", """
            using Api;
            public class Client : Box<int> {
                public Client() : base(9) {}
                public override int Read() => base.Read() + 1;
                public static long Run() {
                    Box<int> b = new Client();
                    return b.Pick(Util.Id<long>(b.Read())) + Box<int>.Count;
                }
            }
            """, ["Client.Run=run"], "--reference", FilePath("Core.ref.dll"));
        Assert.Single(Manifest(app).GetProperty("types").EnumerateArray());
        using var vm = new Runtime(app, [core]);
        Assert.Equal(13L, vm.Call("run"));
        Assert.Equal(42L, vm.CallModule("Core", "id", 42L));
        Compile(Source("NoBox", "class C { Api.Box<long>? x; }"), "--reference", FilePath("Core.ref.dll"))
            .Failure("Missing generic source");
        Compile(Source("NoMethod", "class C { int F() => Api.Util.Id(1); }"), "--reference", FilePath("Core.ref.dll"))
            .Failure("Missing generic source");
    }

    [Fact]
    public void SiblingsShareIdentityDispatchAndStaticRoots()
    {
        var core = Build("Core", Library, [], "--library", "--publish-source");
        string[] options = ["--reference", FilePath("Core.ref.dll"), "--library"];
        var a = Build("A", """
            using Api;
            class Token {}
            public class Producer {
                public static Root Make() {
                    Box<Token>.Count = 100;
                    return new Box<int>(35);
                }
                public static int Count() => Box<int>.Count;
            }
            """, ["Producer.Make=make", "Producer.Count=count"], options);
        var b = Build("B", """
            using Api;
            class Token {}
            public class Extra { public virtual int N() => 1; }
            public class Derived : Box<int> {
                public Derived() : base(40) {}
                public override int Read() => base.Read() + 2;
            }
            public class Consumer {
                public static int Read(Root x) => x is Box<int> box ? Util.Read<int>(box) : -1;
                public static int Last() {
                    var last = Box<int>.Last;
                    return last == null ? -1 : last.Read();
                }
                public static int Update() {
                    var d = new Derived();
                    return Util.Id(Util.Read<int>(d)) + Box<long>.Count + Box<Token>.Count;
                }
            }
            """, ["Consumer.Read=read", "Consumer.Last=last", "Consumer.Update=update"], options);
        var app = Build("Main", """
            public class Main {
                public static int Test() => new Api.Box<int>(1).Read();
            }
            """, ["Main.Test=test"], "--reference", FilePath("Core.ref.dll"),
            "--reference", FilePath("A.ref.dll"), "--reference", FilePath("B.ref.dll"));
        Assert.Single(Manifest(app).GetProperty("types").EnumerateArray());
        using var vm = new Runtime(app, [b, core, a]);
        var root = vm.RootNew();
        vm.CallModule("A", "make", root);
        Assert.Equal(35, vm.CallModule("B", "read", root));
        vm.RootRelease(root);
        vm.Collect();
        Assert.Equal(35, vm.CallModule("B", "last"));
        Assert.Equal(46, vm.CallModule("B", "update"));
        Assert.Equal(4, vm.CallModule("A", "count"));
        Assert.Equal(1, vm.Call("test"));
        Assert.Equal(5, vm.CallModule("A", "count"));
    }

    [Fact]
    public void SourcePackageAndBinaryExportsCanCoexist()
    {
        var core = Build("Core", Library, [], "--library", "--publish-source", "--instantiate", "Api.Box<int>");
        var app = Build("Client", """
            using Api;
            public class Client {
                public static double Run() {
                    return new Box<int>(7).Read() + new Box<double>(1.5).Item;
                }
            }
            """, ["Client.Run=run"], "--reference", FilePath("Core.ref.dll"));
        using var vm = new Runtime(app, [core]);
        Assert.Equal(8.5, vm.Call("run"));
        Assert.DoesNotContain(Manifest(app).GetProperty("types").EnumerateArray(),
            t => t.GetProperty("name").GetString() == "Api.Box<System.Int32>");
        File.AppendAllText(FilePath("Core.sources.json"), " ");
        Compile(Source("Corrupt", "class X {}"), "--reference", FilePath("Core.ref.dll")).Failure("Mismatched source package");
    }

    [Fact]
    public void ConstraintsDefaultsAndRecursiveCalls()
    {
        var app = Build("Types", """
            public interface I { long Get(); }
            public class Data : I { public long N; public long Get() => N; }
            public struct Pair<T> where T : struct {
                public T Value;
                public static T Empty = default;
            }
            public class Test {
                static T Make<T>() where T : Data, new() => new T { N = 8 };
                static long Call<T>(T x) where T : I => x.Get();
                static T Repeat<T>(int n, T value) => n == 0 ? value : Repeat(n - 1, value);
                static T Zero<T>() where T : struct => default(T);
                public static long Run() {
                    Pair<long> p = Zero<Pair<long>>();
                    p.Value = Call(Make<Data>()) + Pair<long>.Empty;
                    return Repeat(3, p).Value;
                }
            }
            """, ["Test.Run=run"], "--no-opt");
        using var vm = new Runtime(app);
        Assert.Equal(8L, vm.Call("run"));
    }

    [Fact]
    public void RejectInvalidSpecialization()
    {
        var src = Source("Constraints", """
            public class Ref<T> where T : class {}
            public class Test { public static T Copy<T>(T x) where T : struct => x; }
            """);
        Compile(src, "--library", "--instantiate", "Ref<int>").Failure("CS0452");
        Compile(src, "--library", "--instantiate", "Test.Copy<Test>").Failure("--instantiate");
        Compile(src, "--library", "--instantiate", "Unknown<int>").Failure("--instantiate");
        Compile(src, "--publish-source").Failure("require --library");
        Compile(Source("Expanding", """
            class Wrap<T> {}
            class C {
                static void Loop<T>() => Loop<Wrap<T>>();
                static void Start() => Loop<int>();
            }
            """)).Failure("expanding recursion");
    }

    [Fact]
    public void PublicSignaturesExportClosedTypes()
    {
        var lib = Build("Public", """
            public class Bag<T> { public T Data; public Bag(T x) { Data = x; } }
            public class Producer { public static Bag<long> Get() => new Bag<long>(42); }
            """, [], "--library");
        var app = Build("Client", "public class Client { public static long F() => Producer.Get().Data; }",
            ["Client.F=f"], "--reference", FilePath("Public.ref.dll"));
        using var vm = new Runtime(app, [lib]);
        Assert.Equal(42L, vm.Call("f"));
        Assert.Single(vm.Manifest.GetProperty("types").EnumerateArray());
    }

    [Fact]
    public void PublishedBodyUsesOriginalPrivateState()
    {
        var core = Build("Core", """
            public class Store<T> {
                T Item { get; }
                public Store(T item) { Item = item; }
                private T Read() => Item;
                public T Get<U>(U other) { Util.Visit(other); return Read(); }
            }
            public static class Util {
                private static int count = 10;
                private static void Touch() { count++; }
                public static void Visit<T>(T value) => Touch();
                public static int Count() => count;
            }
            """, ["Util.Count=count"], "--library", "--publish-source", "--instantiate", "Store<int>");
        var app = Build("Client", """
            public class Client {
                public static int Run() => new Store<int>(12).Get(5L);
            }
            """, ["Client.Run=run"], "--reference", FilePath("Core.ref.dll"));
        using var vm = new Runtime(app, [core]);
        Assert.Equal(12, vm.Call("run"));
        Assert.Equal(11, vm.CallModule("Core", "count"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutoPropertiesAcrossModules(bool publish)
    {
        string[] options = publish ? ["--publish-source"] : ["--instantiate", "Box<Node>"];
        var core = Build("Core", """
            public class Node { public int N { get; init; } = 40; }
            public interface ISlot<T> { T Item { get; set; } }
            public class Box<T> : ISlot<T> {
                public static Box<T>? Last { get; private set; }
                public virtual T Item { get; set; }
                public Box(T item) { Item = item; Last = this; }
            }
            """, [], ["--library", .. options]);
        var app = Build("Client", """
            public class Container : Box<Node> {
                public override Node Item { get; set; } = new Node { N = 1 };
                public Container() : base(new Node()) {}
                public static int Save() {
                    ISlot<Node> slot = new Container();
                    int n = slot.Item.N;
                    slot.Item = new Node { N = n + 2 };
                    return n;
                }
                public static int Read() => Box<Node>.Last!.Item.N;
            }
            """, ["Container.Save=save", "Container.Read=read"], "--reference", FilePath("Core.ref.dll"));
        using var vm = new Runtime(app, [core]);
        Assert.Equal(40, vm.Call("save"));
        vm.Collect();
        Assert.Equal(42, vm.Call("read"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExtensionsAndIndexersAcrossModules(bool publishSource, bool optimize)
    {
        string[] options = optimize ? [] : ["--no-opt"];
        string[] specialization = publishSource ? ["--publish-source"] : ["--instantiate", "Ops.Identity<Counter>"];
        var lib = Build("Api", """
            public struct Counter {
                public int N = 5;
                public Counter() { N++; }
            }
            public static class Ops {
                public static T Identity<T>(this T value) => value;
                public static void Add(this ref Counter c, int n = 3) => c.N += n;
                public static int Read(this ref readonly Counter c) => c.N;
            }
            public interface ICells { int this[int i] { get; set; } }
            public class Cells : ICells {
                int n;
                public int Initial { init => n = value; }
                public virtual int this[int i] { get => n + i; set => n = value - i; }
                public static int Update(ICells cells) => cells[2] += 3;
            }
            """, [], ["--library", .. specialization, .. options]);
        var app = Build("App", """
            public class Derived : Cells {
                public override int this[int i] { get => base[i] + 1; set => base[i] = value * 2; }
                public static int Extensions() {
                    Counter original = new();
                    var copy = original.Identity();
                    copy.Add();
                    return original.Read() * 10 + copy.Read();
                }
                public static int Dispatch() {
                    Derived cells = new() { Initial = 4 };
                    int result = Update(cells);
                    return result * 100 + cells[0];
                }
            }
            """, ["Derived.Extensions=extensions", "Derived.Dispatch=dispatch"],
            ["--reference", FilePath("Api.ref.dll"), .. options]);
        using var vm = new Runtime(app, [lib]);
        Assert.Equal(6_9, vm.Call("extensions"));
        Assert.Equal(10_19, vm.Call("dispatch"));
    }

    [Fact]
    public void OverrideThroughNonGenericLibraryBase()
    {
        var lib = Build("Core", """
            public interface INext<T> { T Next(T x); }
            public interface INumber : INext<int> {}
            public class Base<T> { public virtual T Next(T x) => x; }
            public class Layer : Base<int> {
                public static int Apply(Layer receiver) => receiver.Next(20);
                public static int ViaInterface(INumber receiver) => receiver.Next(20);
            }
            """, [], "--library");
        var app = Build("Child", """
            public class Child : Layer, INumber {
                public override int Next(int x) => x + 1;
                public static int Run() => Layer.Apply(new Child()) + Layer.ViaInterface(new Child());
            }
            """, ["Child.Run=run"], "--reference", FilePath("Core.ref.dll"));
        using var vm = new Runtime(app, [lib]);
        Assert.Equal(42, vm.Call("run"));
    }
}
