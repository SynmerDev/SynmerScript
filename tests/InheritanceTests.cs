using System.Buffers.Binary;

namespace SynmerScript.Tests;

public class InheritanceTests : Scripts
{
    [Fact]
    public void GetterOnlyVirtualUpdateInConstructor()
    {
        var wasm = Build("GetOnly", """
            public class Base {
                public virtual int N { get; } = 2;
                protected Base() { N++; }
            }
            public class Derived : Base {
                public override int N { get; } = 5;
                int Read() => base.N * 10 + N;
                public static int Run() => new Derived().Read();
            }
            """, ["Derived.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(65, vm.Call("run"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConstructionAndSlots(bool optimize)
    {
        var wasm = Build("Hierarchy", """
            public class Leaf : Middle {
                int seed = Init();
                static int calls;
                static int Init() => ++calls + 40;
                public Leaf() : this(3) { seed += 2; }
                Leaf(int value) : base(value) { seed += 10; }
                public override int Read() => seed;
                public override int Extra() => base.Extra() + 1;
                public static int Run() {
                    Leaf l = new Leaf();
                    Middle m = l;
                    Base b = m;
                    return b.AtStart * 10000 + b.Read() * 100 + b.Extra() * 10 + m.Extra();
                }
            }
            public abstract class Middle : Base {
                public Middle(int x) : base(value: x) {}
                public new virtual int Extra() => 5;
            }
            public abstract class Base {
                public int AtStart;
                protected Base(int value) { AtStart = Read() + value; }
                public abstract int Read();
                public virtual int Extra() => 2;
            }
            """, ["Leaf.Run=run"], optimize ? ["--wat"] : ["--wat", "--no-opt"]);
        Assert.Contains("call_indirect", File.ReadAllText(FilePath("Hierarchy.wat")));
        using var vm = new Runtime(wasm);
        Assert.Equal(445326, vm.Call("run"));
        Assert.Equal(455426, vm.Call("run"));
    }

    [Fact]
    public void SynthesizedConstructorSelectsAccessibleBase()
    {
        var wasm = Build("Implicit", """
            public class Parent {
                public int N;
                private Parent() { N = -1; }
                protected Parent(in int n = 18) { N = n; }
            }
            public class Child : Parent {
                public static int Run() => new Child().N;
            }
            """, ["Child.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(18, vm.Call("run"));
    }

    [Fact]
    public void CrossModuleOverridesAndRoots()
    {
        var game = Build("Game", """
            public class Node { public int N; }
            public abstract class Actor {
                private Node keep;
                protected int state;
                protected Actor(int n = 7) { state = n; keep = new Node { N = n + 1 }; }
                public abstract int Value { get; set; }
                public int Kept() => keep.N;
                protected virtual int Code() => state;
                public virtual int Tick(int delta) { Value += delta; return Code() + Value; }
                public abstract int Read();
                public static int Run(Actor actor) => actor.Tick(3);
            }
            """, ["Actor.Read=read", "Actor.Run=run", "Actor.Tick=tick", "Actor.Kept=kept"], "--library");
        string gameRef = FilePath("Game.ref.dll");
        var layer = Build("Layer", """
            public class Mob : Actor {
                protected Node more = new Node { N = 12 };
                public override int Value { get => state; set => state = value; }
                protected sealed override int Code() => base.Code() * 10;
                public override int Read() => more.N;
            }
            """, [], "--library", "--reference", gameRef);
        var mod = Build("Mod", """
            public sealed class Zombie : Mob {
                public override int Value { get => base.Value; set => base.Value = value + 1; }
                public override int Tick(int delta) => base.Tick(delta) + 1000;
                public override int Read() => base.Read() + Kept();
                public static Actor Make() => new Zombie();
                public static int FromMod(Actor a) => a.Read() + a.Value;
            }
            """, ["Zombie.Make=make", "Zombie.FromMod=fromMod"],
            "--reference", gameRef, "--reference", FilePath("Layer.ref.dll"));
        using var vm = new Runtime(mod, [layer, game]);
        var root = vm.RootNew();
        vm.Call("make", root);
        uint address = vm.RootGet(root);
        Assert.Equal(7, BinaryPrimitives.ReadInt32LittleEndian(vm.Read(address + 4, 4)));
        var layout = vm.Manifest.GetProperty("types")[0].GetProperty("layout");
        Assert.Equal(12, layout.GetProperty("size").GetInt32());
        Assert.Equal([0, 8], layout.GetProperty("references").EnumerateArray().Select(r => r.GetInt32()));
        vm.Collect();
        Assert.Equal(8, vm.CallModule("Game", "kept", root));
        Assert.Equal(20, vm.CallModule("Game", "read", root));
        Assert.Equal(27, vm.Call("fromMod", root));
        Assert.Equal(1121, vm.CallModule("Game", "run", root));
        Assert.Equal(1143, vm.CallModule("Game", "tick", root, 1));
    }

    [Fact]
    public void InheritedAccessorsAndTypedCalls()
    {
        var wasm = Build("Accessors", """
            public struct Pair { public long X; public double Y; }
            public class A {
                public int N;
                public virtual int P { get => N; set => N = value; }
                public virtual Pair Map(ref int count, long x, double y) {
                    count++;
                    return new Pair { X = x, Y = y };
                }
                public virtual int Map(int n) => n;
            }
            public class B : A {
                public new int N = 30;
                public override int P => base.P + 1;
                public override Pair Map(ref int count, long x, double y) => base.Map(ref count, x + 1, y * 2);
                public override int Map(int n) => n + N;
                public static int Run() {
                    var b = new B();
                    b.P = 3;
                    b.P++;
                    A a = b;
                    int count = 0;
                    var p = a.Map(ref count, 10L, 1.5);
                    return a.N * 1000 + a.P * 100 + a.Map(count) + (int)p.X + checked((int)p.Y);
                }
            }
            """, ["B.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(5645, vm.Call("run"));
    }

    [Fact]
    public void AbstractConstructionIsRejected()
    {
        var path = Source("Abstract", "public abstract class A { public A() {} }");
        Compile(path, "--export", "A.new").Failure("exactly one public method");
    }

    [Fact]
    public void ReferenceConversions()
    {
        var wasm = Build("Casts", """
            public class A {}
            public class B : A { public int Id = 41; }
            public class C : B {}
            public class D : A {}
            public class Test {
                public static int Run(int kind) {
                    A? a = null;
                    if (kind == 1) a = new C();
                    if (kind == 2) a = new D();
                    B? b = a as B;
                    if (a is B typed && b == typed && a is C)
                        return ((B)a).Id + 1;
                    if (b != null) return -1;
                    return (B?)a == null ? 0 : 1;
                }
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(42, vm.Call("run", 1));
        Assert.Equal(0, vm.Call("run", 0));
        Assert.Throws<TrapException>(() => vm.Call("run", 2));
    }
}
