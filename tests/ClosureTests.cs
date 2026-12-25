namespace SynmerScript.Tests;

public class ClosureTests : Scripts
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EscapingClosuresShareVariablesPerActivation(bool optimize)
    {
        var wasm = Build("Counters", """
            using System;
            public class Counter {
                int value;
                Action advance;
                Func<int> read;
                public Counter(int seed) {
                    int local = 0;
                    read = () => seed * 100 + local * 10 + value;
                    advance = () => { seed++; local += 2; value += 3; };
                    seed++;
                    local++;
                }
                public int Read() => read();
                public void Advance() => advance();
            }
            """, ["Counter.new=create", "Counter.Read=read", "Counter.Advance=advance"],
            optimize ? [] : ["--no-opt"]);
        using var vm = new Runtime(wasm);
        var a = vm.RootNew();
        var b = vm.RootNew();
        vm.Call("create", 2, a);
        vm.Call("create", 6, b);
        Assert.Equal(310, vm.Call("read", a));
        vm.Call("advance", a);
        vm.Collect();
        Assert.Equal(433, vm.Call("read", a));
        vm.Call("advance", a);
        Assert.Equal(556, vm.Call("read", a));
        // The two delegates still refer to their Counter, forming a cycle.
        uint address = vm.RootGet(a);
        vm.RootRelease(a);
        vm.Collect();
        var fresh = vm.RootNew();
        vm.Call("create", 9, fresh);
        Assert.Equal(address, vm.RootGet(fresh));
        Assert.Equal(710, vm.Call("read", b));
    }

    [Fact]
    public void NestedAndRecursiveLambdas()
    {
        var wasm = Build("Nested", """
            using System;
            public static class Test {
                static Func<int, Func<int>> Make(int sum) => step => () => sum += step++;
                public static int Nested() {
                    var make = Make(10);
                    var a = make(1);
                    var b = make(10);
                    return a() * 10000 + b() * 100 + a();
                }
                public static int Recursive(int n) {
                    Func<int, int>? fact = null;
                    fact = x => x == 0 ? 1 : x * fact!(x - 1);
                    return fact(n);
                }
            }
            """, ["Test.Nested=nested", "Test.Recursive=recursive"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(11_21_23, vm.Call("nested"));
        Assert.Equal(120, vm.Call("recursive", 5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LoopCaptureScopes(bool optimize)
    {
        var wasm = Build("Loops", """
            using System;
            using System.Runtime.CompilerServices;
            [InlineArray(3)] struct Values { int first; }
            delegate void Fill(Span<int> data);
            public static class Test {
                public static int For() {
                    int trace = 0;
                    Action? run = null;
                    for (int i = 0; i < 3; i++) {
                        int copy = i;
                        run += () => trace = trace * 100 + i * 10 + copy;
                    }
                    run!();
                    return trace;
                }
                public static int ForEach() {
                    Values items = default;
                    Fill fill = data => { data[0] = 4; data[1] = 5; data[2] = 6; };
                    fill(items);
                    int trace = 0;
                    Action? run = null;
                    foreach (int item in items)
                        run += () => trace = trace * 10 + item;
                    items[0] = 9;
                    run!();
                    return trace;
                }
            }
            """, ["Test.For=loop", "Test.ForEach=each"], optimize ? [] : ["--no-opt"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(30_31_32, vm.Call("loop"));
        Assert.Equal(456, vm.Call("each"));
    }

    [Fact]
    public void CapturedStructAssignmentReadsOldValue()
    {
        var wasm = Build("Swap", """
            using System;
            struct Pair { public int X, Y; }
            public static class Test {
                public static int Run() {
                    Pair pair = new() { X = 2, Y = 4 };
                    Func<Pair> read = () => pair;
                    pair = new Pair { X = read().Y, Y = read().X };
                    return read().X * 10 + read().Y;
                }
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(42, vm.Call("run"));
    }

    [Fact]
    public void LoopConditionsAndSwitchGuards()
    {
        var wasm = Build("Guards", """
            using System;
            public static class Test {
                static bool Next(int n, out int value) { value = n; return n <= 3; }
                static bool Save(ref int n, Action save) { save(); n++; return false; }
                public static int Run() {
                    int i = 0, trace = 0;
                    Action? run = null;
                    while (Next(++i, out var item)) {
                        switch (item) {
                            case var x when Save(ref x, () => run += () => trace = trace * 10 + x):
                            default:
                                run += () => trace = trace * 10 + item;
                                break;
                            case var y when y == 2:
                                run += () => trace = trace * 10 + y + 5;
                                continue;
                        }
                        item++;
                    }
                    run!();
                    return trace;
                }
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm);
        // Each failed guard leaves an escaping closure that observes the ref write.
        Assert.Equal(22_37_44, vm.Call("run"));
    }

    [Fact]
    public void ConstructorInitializerAndPatternVariables()
    {
        var wasm = Build("Scopes", """
            using System;
            public class Parent { public Parent(int n) {} }
            public class Child : Parent {
                Func<int> next;
                static int Init(int n, out int copy) => copy = n;
                public Child(int n) : base(Init(n, out var start)) { next = () => start++; }
                static Func<int> Capture(int value) => value switch { var x => () => x };
                public static int Run() {
                    var a = new Child(1);
                    var b = new Child(4);
                    var read = Capture(a.next());
                    return a.next() * 100 + b.next() * 10 + read();
                }
            }
            """, ["Child.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(241, vm.Call("run"));
    }

    [Fact]
    public void InFlightEventKeepsCapturedStructAliveUntilReturn()
    {
        var wasm = Build("Lifetime", """
            using System;
            [System.Runtime.CompilerServices.InlineArray(4500)] struct Buffer { int first; }
            public class Item {
                Buffer data;
                public Item(int n) => data[0] = n;
                public int Read() => data[0];
            }
            struct Link { public Item Target; }
            public static class Test {
                static event Action? Pending;
                static int result;
                static void ClearAndAllocate() {
                    Pending = null;
                    for (int i = 0; i < 8; i++) _ = new Item(100 + i);
                }
                public static void Bind(Item item, int bonus) {
                    Link link = new() { Target = item };
                    Pending += ClearAndAllocate;
                    Pending += () => result = link.Target.Read() + bonus;
                }
                public static int Fire() { result = 0; Pending?.Invoke(); return result; }
            }
            """, ["Item.new=create", "Test.Bind=bind", "Test.Fire=fire"]);
        // Eight 18 KiB allocations force collection after the first handler clears the static root.
        using var vm = new Runtime(wasm, initialPages: 2, maxPages: 2, stackBytes: 4096, hostCapacity: 4, workCapacity: 16);
        var root = vm.RootNew();
        vm.Call("create", 40, root);
        uint address = vm.RootGet(root);
        vm.Call("bind", root, 2);
        vm.RootRelease(root);
        vm.Collect();
        Assert.Equal(42, vm.Call("fire"));
        Assert.Equal(0, vm.Call("fire"));
        vm.Collect();
        var fresh = vm.RootNew();
        vm.Call("create", 7, fresh);
        Assert.Equal(address, vm.RootGet(fresh));
    }

    [Fact]
    public void RepeatedCombinationAndRemovalUnderHeapPressure()
    {
        var wasm = Build("Churn", """
            using System;
            public static class Test {
                public static int Run(int count) {
                    int total = 0;
                    Action<int> add = n => total += n;
                    for (int i = 0; i < count; i++) {
                        Action<int>? list = add + add + add;
                        list -= add;
                        list!(1);
                    }
                    return total;
                }
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm, initialPages: 4, maxPages: 4, stackBytes: 16384, workCapacity: 256);
        Assert.Equal(40_000, vm.Call("run", 20_000));
    }
}
