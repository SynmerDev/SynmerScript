using System.Text.Json.Nodes;

namespace SynmerScript.Tests;

public class InterfaceTests : Scripts
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MultipleInterfacesAndExplicitMembers(bool optimize)
    {
        var wasm = Build("Dispatch", """
            public class Counter : IBoth, IOther {
                int value;
                public int Value { get => value; set => this.value = value; }
                int IOther.Value { get => value + 10; set => this.value = value * 2; }
                public int Add(int n) => value + n;
                public int Add(long n) => value + (int)n * 2;
                int IOther.Add(int n) => value - n;
                public int Read() => value;
                public static int Run() {
                    IBoth both = new Counter();
                    IOther other = (IOther)both;
                    other.Value = 3;
                    both.Value++;
                    ILeft left = both;
                    return both.Read() * 10000 + other.Value * 1000 + left.Add(2) * 100
                        + both.Add(1L) * 10 + other.Add(4);
                }
            }
            public interface IBoth : ILeft, IRight {}
            public interface ILeft : IRoot { int Add(int n); int Add(long n); }
            public interface IRight : IRoot { int Value { get; set; } }
            public interface IRoot { int Read(); }
            public interface IOther { int Value { get; set; } int Add(int n); }
            """, ["Counter.Run=run"], optimize ? ["--wat"] : ["--wat", "--no-opt"]);
        var wat = File.ReadAllText(FilePath("Dispatch.wat"));
        Assert.Contains("call_indirect", wat);
        Assert.Contains("(call $ss_interface", wat);
        using var vm = new Runtime(wasm);
        Assert.Equal(3, vm.Manifest.GetProperty("abi").GetInt32());
        var counter = vm.Manifest.GetProperty("types").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "Counter");
        Assert.Equal(5, counter.GetProperty("class").GetProperty("interfaces").GetArrayLength());
        Assert.Equal(4, counter.GetProperty("layout").GetProperty("size").GetInt32());
        Assert.Equal(87993, vm.Call("run"));
    }

    [Fact]
    public void HiddenAndReimplementedMembers()
    {
        var wasm = Build("Remap", """
            public interface I { int Read(); }
            public class Base : I { public int Read() => 1; }
            public class Hidden : Base { public new int Read() => 2; }
            public class Remap : Hidden, I { public new virtual int Read() => 3; }
            public class Leaf : Remap { public override int Read() => 4; }
            public static class Test {
                static int Read(I item) => item.Read();
                public static int Run() => Read(new Hidden()) * 100 + Read(new Remap()) * 10 + Read(new Leaf());
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(134, vm.Call("run"));
    }

    [Fact]
    public void InterfaceCastsAndReferenceIdentity()
    {
        var wasm = Build("Casts", """
            public interface IMarker {}
            public interface IValue : IMarker { int Get(); }
            public class Base {}
            public class A : Base, IValue { public int Get() => 42; }
            public class B : Base, IMarker {}
            public class Test {
                public static int Run(int kind) {
                    Base? item = null;
                    if (kind == 1) item = new A();
                    if (kind == 2) item = new B();
                    IMarker? marker = item as IMarker;
                    if (marker is IValue value && item is IMarker && value is A a)
                        return a == value && (A)marker == item && marker == (item as IValue) ? value.Get() : -1;
                    if (item is IValue || (marker as IValue) != null) return -2;
                    return (IValue?)marker == null ? 0 : -3;
                }
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(42, vm.Call("run", 1));
        Assert.Equal(0, vm.Call("run", 0));
        Assert.Throws<TrapException>(() => vm.Call("run", 2));
    }

    [Fact]
    public void TypedCallKeepsReceiverAlive()
    {
        var wasm = Build("Values", """
            [System.Runtime.CompilerServices.InlineArray(4500)]
            public struct Buffer { int first; }
            public struct Result { public long Sum; public double Scale; }
            public interface ICalc { Result Map(ref int n, long x, double scale = 2.5); }
            public class Calc : ICalc {
                Buffer data;
                public Calc(int n) { data[0] = n; }
                public Result Map(ref int n, long x, double scale) {
                    n++;
                    return new Result { Sum = data[0] + x, Scale = scale * n };
                }
            }
            public class Test {
                ICalc? current;
                static int calls;
                ICalc Take() { calls++; return current == null ? new Calc(-1) : current; }
                long Clear() {
                    current = null;
                    for (int i = 0; i < 10; i++) _ = new Calc(100 + i);
                    return 12L;
                }
                public static int Run() {
                    Test test = new Test { current = new Calc(30) };
                    int n = 1;
                    Result result = test.Take().Map(ref n, test.Clear());
                    return (int)result.Sum * 1000 + checked((int)result.Scale) * 100 + n * 10 + calls;
                }
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm, initialPages: 2, maxPages: 2, stackBytes: 4096, hostCapacity: 4, workCapacity: 8);
        Assert.Equal(42521, vm.Call("run"));
    }

    [Fact]
    public void MismatchedInterfaceReference()
    {
        Build("Contract", "public interface I { int Read(); }", []);
        string client = Source("Client", "class C : I { public int Read() => 1; }");
        string path = FilePath("Contract.json");
        var manifest = JsonNode.Parse(File.ReadAllBytes(path))!;
        var type = manifest["types"]![0]!;
        var methods = type["interfaceMethods"]!.AsArray();
        void Check(string message)
        {
            File.WriteAllText(path, manifest.ToJsonString());
            Compile(client, "--reference", FilePath("Contract.ref.dll")).Failure(message);
        }
        methods.Add(JsonNode.Parse("""{"method":"M:I.Extra","slot":1,"signature":"(param i32)"}"""));
        Check("Unexpected interface members");
        methods[0]!["slot"] = 1;
        Check("Virtual method mismatch");
        type.AsObject().Remove("interfaceMethods");
        Check("Invalid interface metadata");
    }

    [Fact]
    public void InheritedExplicitMembersAcrossModules()
    {
        var parent = Build("Parent", """
            public interface I { int Read(); int Value { get; set; } int Code(); }
            public class Base : I {
                int n;
                int I.Read() => 1;
                int I.Value { get => n; set => n = value; }
                public int Code() => 2;
            }
            """, [], "--library");
        var child = Build("Child", """
            public interface IDerived : I { new int Read(); }
            public class Child : Base, IDerived {
                int IDerived.Read() => 3;
                public new int Code() => 4;
                public static int Run() {
                    IDerived child = new Child();
                    I parent = child;
                    child.Value = 5;
                    return parent.Read() * 1000 + child.Read() * 100 + parent.Code() * 10 + parent.Value;
                }
            }
            """, ["Child.Run=run"], "--reference", FilePath("Parent.ref.dll"));
        using var vm = new Runtime(child, [parent]);
        Assert.Equal(1345, vm.Call("run"));
    }

    [Fact]
    public void CrossModuleDispatchAndRoots()
    {
        var api = Build("Api", """
            public interface ICounter { int Read(); int Value { get; set; } }
            public interface ITag { int Read(); }
            public interface IMore : ICounter { int Extra(); }
            public class Parent { public int Extra() => 9; }
            public static class Api {
                static ICounter? saved;
                public static void Save(ICounter? item) { saved = item; }
                public static int Step() {
                    if (saved == null) return -1;
                    saved.Value += 2;
                    return saved.Read();
                }
            }
            """, ["ICounter.Read=read", "ITag.Read=tag", "Api.Save=save", "Api.Step=step"], "--library");
        var layer = Build("Layer", """
            public abstract class Counter : Parent, IMore, ITag {
                int n = 5;
                public abstract int Read();
                int ITag.Read() => 17;
                public virtual int Value { get => n; set => n = value; }
            }
            """, [], "--library", "--reference", FilePath("Api.ref.dll"));
        var mod = Build("Mod", """
            public class Leaf : Counter {
                public override int Read() => Value * 10;
                public override int Value { set => base.Value = value + 1; }
                public static IMore Make() => new Leaf();
                public static int Use(IMore x) => x.Read() + x.Extra() + ((ITag)x).Read();
            }
            public class Wrong {}
            """, ["Leaf.Make=make", "Leaf.Use=use", "Wrong.new=wrong"],
            "--reference", FilePath("Api.ref.dll"), "--reference", FilePath("Layer.ref.dll"));
        using var vm = new Runtime(mod, [layer, api]);
        var root = vm.RootNew();
        vm.CallModule("Api", "save", root);
        Assert.Equal(-1, vm.CallModule("Api", "step"));
        vm.Call("make", root);
        Assert.Equal(76, vm.Call("use", root));
        Assert.Equal(50, vm.CallModule("Api", "read", root));
        Assert.Equal(17, vm.CallModule("Api", "tag", root));
        vm.CallModule("Api", "save", root);
        vm.RootRelease(root);
        vm.Collect();
        Assert.Equal(80, vm.CallModule("Api", "step"));
        var wrong = vm.RootNew();
        vm.Call("wrong", wrong);
        Assert.Throws<TrapException>(() => vm.CallModule("Api", "save", wrong));
    }
}
