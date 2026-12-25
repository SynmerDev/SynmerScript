namespace SynmerScript.Tests;

public class HeapModules : Scripts
{
    public string Pool { get; }
    public string Main { get; }

    public HeapModules()
    {
        Pool = Build("Pool", """
            using System.Runtime.CompilerServices;
            [InlineArray(4500)] public struct Payload { int first; }
            public class Big {
                public int Value;
                public Payload Data;
                public Big(int n, bool churn) {
                    Value = n;
                    Data[0] = n;
                    Data[1] = n + 1;
                    if (churn) Churn();
                }
                public static Big Make(int n) => new Big(n, false);
                public static void Churn() {
                    for (int i = 0; i < 8; ++i) _ = Make(90 + i);
                }
                public int Read() => Value;
                public int Combine(Big other) => Value * 100 + other.Value;
                public Big Next(int offset) => Make(Value + offset);
                public static Big operator +(Big a, Big b) { a.Value = a.Combine(b); return a; }
            }
            public class Ring {
                public int Value;
                public Ring? Next;
                public Ring(int n) => Value = n;
                public static Ring Make(int n) => new Ring(n);
                public int Read() => Value;
            }
            """, ["Big.Read=read", "Ring.Read=ringValue"], "--library");
        Main = Build("Graph", """
            using System;
            struct Link {
                public int Weight;
                public Big? Target;
                public Link(int n) {
                    Target = Big.Make(n);
                    Big.Churn();
                    Weight = 2;
                }
            }
            public static class Graph {
                static Big? pending;
                static Ring? head;
                public static Big Seed() {
                    var item = Big.Make(42);
                    pending = item;
                    return item;
                }
                public static Big? StackOnly() {
                    Link link = default;
                    link.Target = pending;
                    pending = null;
                    Big.Churn();
                    return link.Target;
                }
                static int Pair(Big a, Big b) => a.Value * 100 + b.Value;
                static int Offset() { Big.Churn(); return 1; }
                public static int Conditional() => Pair(Big.Make(10)?.Next(Offset())!, Big.Make(Offset()));
                static Link MakeLink() => new(40);
                public static int Construct() {
                    Link link = MakeLink();
                    Big.Churn();
                    return link.Target is Big b ? b.Value + link.Weight : -1;
                }
                static (byte Tag, (Big Item, int Offset) Pair) MakeTuple() => (1, (Big.Make(40), Offset()));
                public static int TupleRoot() {
                    var value = MakeTuple();
                    Big.Churn();
                    return value.Tag + value.Pair.Item.Value + value.Pair.Offset;
                }
                static Big Current { get => Big.Make(11); set {} }
                public static int Update() => (Current += new Big(22, true)).Value;
                public static int Args(bool receiver) {
                    _ = Big.Make(80);
                    _ = Big.Make(81);
                    if (receiver)
                        return Big.Make(11).Combine(new Big(22, true));
                    return Pair(Big.Make(11), new Big(22, true));
                }
                public static int View() {
                    Span<int> s = Big.Make(31).Data;
                    Big.Churn();
                    int sum = 0;
                    foreach (int item in s) {
                        sum += item;
                        if (s.Length == 0) break;
                        s = default;
                        Big.Churn();
                    }
                    return sum;
                }
                public static int Inline() {
                    int sum = 0, count = 0;
                    foreach (int n in Big.Make(31).Data) {
                        sum += n;
                        if (++count == 2) break;
                        Big.Churn();
                    }
                    return sum;
                }
                static bool Reject() { Big.Churn(); return false; }
                public static int Guard() {
                    for (int i = 0; i < 1; ++i) {
                        switch (Big.Make(37)) {
                            case not null when Reject(): return -1;
                            case Big item when item.Value == 37: continue;
                            default: return -2;
                        }
                    }
                    // All three blocks are needed here. The key and item must both be out of scope.
                    return Pair(Big.Make(11), new Big(22, true));
                }
                public static int ExitScope() {
                    for (int i = 0; i < 1; ++i) {
                        switch (i) {
                            case 0:
                                Big local = Big.Make(1);
                                if (Big.Make(2) != null) continue;
                                return local.Value;
                        }
                    }
                    return Pair(Big.Make(11), new Big(22, true));
                }
                public static Ring Cycle() {
                    var a = new Ring(5);
                    var b = Ring.Make(6);
                    a.Next = b;
                    b.Next = a;
                    head = a;
                    return a;
                }
                public static Ring? Head() => head;
                public static void Clear() => head = null;
                public static Ring Fresh() => Ring.Make(7);
            }
            """, ["Graph.Seed=seed", "Graph.StackOnly=stack", "Graph.Args=args", "Graph.View=view",
                "Graph.Inline=inline", "Graph.Guard=guard", "Graph.Update=update", "Graph.Construct=construct",
                "Graph.Conditional=conditional", "Graph.TupleRoot=tuple",
                "Graph.ExitScope=exit", "Graph.Cycle=cycle", "Graph.Head=head", "Graph.Clear=clear", "Graph.Fresh=fresh"],
            "--reference", FilePath("Pool.ref.dll"));
    }

    // Two pages leave room for exactly three 18,016-byte blocks after the fixed areas.
    // The fourth allocation must collect, even inside the second argument's constructor.
    public Runtime Open(int maxPages = 2) => new(Main, [Pool], initialPages: 2, maxPages: maxPages,
        stackBytes: 4096, hostCapacity: 4, workCapacity: 8);
}

public class GcTests(HeapModules scripts) : IClassFixture<HeapModules>
{
    [Fact]
    public void ReadAgainAfterGrowth()
    {
        using var vm = scripts.Open(maxPages: 3);
        var first = vm.RootNew();
        vm.Call("seed", first);
        uint address = vm.RootGet(first);
        var before = vm.Read(address, 4);
        vm.Call("seed", vm.RootNew());
        vm.Call("seed", vm.RootNew());
        Assert.ThrowsAny<ArgumentException>(() => vm.Read(2 * 65536, 1));
        vm.Call("seed", vm.RootNew());
        Assert.Single(vm.Read(2 * 65536, 1));
        Assert.Equal(address, vm.RootGet(first));
        Assert.Equal(before, vm.Read(vm.RootGet(first), 4));
    }

    [Fact]
    public void StackLinkAcrossModules()
    {
        using var vm = scripts.Open();
        var slot = vm.RootNew();
        vm.Call("seed", slot);
        uint address = vm.RootGet(slot);
        vm.RootSet(slot, 0);
        vm.Call("stack", slot);
        Assert.Equal(address, vm.RootGet(slot));
        Assert.Equal(42, vm.CallModule("Pool", "read", slot));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void EarlierOperandSurvivesAllocationAndConstructor(int receiver)
    {
        using var vm = scripts.Open();
        Assert.Equal(1122, vm.Call("args", receiver));
    }

    [Fact]
    public void ConditionalAccessKeepsReceiverAndResultAlive()
    {
        using var vm = scripts.Open();
        Assert.Equal(1101, vm.Call("conditional"));
    }

    [Fact]
    public void StructResultRootedDuringAndAfterConstruction()
    {
        using var vm = scripts.Open();
        Assert.Equal(42, vm.Call("construct"));
    }

    [Fact]
    public void NestedTupleKeepsReferenceAcrossCollection()
    {
        using var vm = scripts.Open();
        Assert.Equal(42, vm.Call("tuple"));
    }

    [Fact]
    public void OperatorKeepsGetterResultAcrossAllocation()
    {
        using var vm = scripts.Open();
        Assert.Equal(1122, vm.Call("update"));
    }

    [Fact]
    public void ViewAndIterationKeepOwner()
    {
        using var vm = scripts.Open();
        Assert.Equal(63, vm.Call("view"));
    }

    [Fact]
    public void InlineIterationKeepsTemporaryOwner()
    {
        using var vm = scripts.Open();
        Assert.Equal(63, vm.Call("inline"));
    }

    [Fact]
    public void SwitchKeySurvivesGuardAndIsReleasedOnContinue()
    {
        using var vm = scripts.Open();
        Assert.Equal(1122, vm.Call("guard"));
    }

    [Fact]
    public void ContinueClearsBranchAndConditionRoots()
    {
        using var vm = scripts.Open();
        Assert.Equal(1122, vm.Call("exit"));
    }

    [Fact]
    public void StaticRootOwnsCrossModuleCycle()
    {
        using var vm = scripts.Open();
        var slot = vm.RootNew();
        vm.Call("cycle", slot);
        uint first = vm.RootGet(slot);
        vm.RootSet(slot, 0);
        vm.Collect();
        vm.Call("fresh", slot);
        Assert.Equal(first + 32, vm.RootGet(slot));
        vm.RootSet(slot, 0);
        vm.Call("head", slot);
        Assert.Equal(first, vm.RootGet(slot));
        Assert.Equal(5, vm.CallModule("Pool", "ringValue", slot));
        vm.RootRelease(slot);
        vm.Call("clear");
        vm.Collect();
        var next = vm.RootNew();
        vm.Call("fresh", next);
        Assert.Equal(first, vm.RootGet(next));
    }
}
