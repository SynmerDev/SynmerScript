namespace SynmerScript.Tests;

public class DelegateTests : Scripts
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MethodGroupsAndAnonymousFunctions(bool optimize)
    {
        var wasm = Build("Targets", """
            using System;
            public delegate T Map<T>(T value);
            public struct Counter {
                public int N;
                public int Tick() => ++N;
            }
            public static class Test {
                static T Id<T>(T x) => x;
                public static long Generic(long n) {
                    var map = new Map<long>(Id);
                    var forward = new Func<long, long>(map);
                    return forward.Invoke(n);
                }
                public static float Intrinsic(float x) {
                    Func<float, float> root = MathF.Sqrt;
                    return root(x);
                }
                public static int Anonymous(int n) {
                    Predicate<int> positive = static x => x > 0;
                    Converter<int, int> twice = delegate(int x) { return 2 * x; };
                    Comparison<int> compare = (a, b) => a - b;
                    Func<int, int> fallback = delegate { return 7; };
                    return positive(n) ? compare(twice(n), n) : fallback(n);
                }
                public static int Snapshot() {
                    Counter counter = default;
                    Func<int> tick = counter.Tick;
                    Func<int> read = () => counter.N;
                    counter.N = 8;
                    return tick() * 100 + tick() * 10 + read();
                }
            }
            """, ["Test.Generic=generic", "Test.Intrinsic=root", "Test.Anonymous=anonymous", "Test.Snapshot=snapshot"],
            optimize ? [] : ["--no-opt"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(5, vm.Manifest.GetProperty("abi").GetInt32());
        Assert.Equal(9_000_000_001L, vm.Call("generic", 9_000_000_001L));
        Assert.Equal(6f, vm.Call("root", 36f));
        Assert.Equal(13, vm.Call("anonymous", 13));
        Assert.Equal(7, vm.Call("anonymous", -1));
        Assert.Equal(128, vm.Call("snapshot"));
    }

    [Fact]
    public void MethodGroupIdentityAndDispatch()
    {
        var wasm = Build("Dispatch", """
            using System;
            public interface I { int Read(); }
            public class Base : I { public virtual int Read() => 1; }
            public class Derived : Base {
                public int Value;
                public override int Read() => Value;
                public Func<int> Original() => base.Read;
            }
            public static class Test {
                static int calls;
                static Derived Take(Derived item) { calls++; return item; }
                static int Plus(this Derived item, int n) => item.Value + n;
                public static int Run() {
                    var item = new Derived { Value = 5 };
                    Base parent = item;
                    I contract = item;
                    Func<int> read = Take(item).Read;
                    Func<int> original = item.Original();
                    Func<int, int> add = item.Plus;
                    if (read != parent.Read || read != contract.Read) return -1;
                    if (read == original) return -2;
                    if (read == new Derived { Value = 5 }.Read) return -3;
                    item.Value++;
                    return calls * 1000 + read() * 100 + original() * 10 + add(2);
                }
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(1618, vm.Call("run"));
    }

    [Fact]
    public void StaticAbstractMethodGroups()
    {
        var wasm = Build("Constrained", """
            using System;
            interface IMap { static abstract int Apply(int n); }
            struct Double : IMap { public static int Apply(int n) => 2 * n; }
            class Square : IMap { static int IMap.Apply(int n) => n * n; }
            public static class Test {
                static Func<int, int> Bind<T>() where T : IMap => T.Apply;
                public static int Run() {
                    var twice = Bind<Double>();
                    var square = Bind<Square>();
                    if (twice != Double.Apply || square == twice || square != Bind<Square>()) return -1;
                    return square(twice(3));
                }
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(36, vm.Call("run"));
    }

    [Fact]
    public void MulticastRemovalAndEquality()
    {
        var wasm = Build("Lists", """
            using System;
            public static class Test {
                static int trace;
                static void A() => trace = trace * 10 + 1;
                static void B() => trace = trace * 10 + 2;
                static void C() => trace = trace * 10 + 3;
                static int Run(Action? list) { trace = 0; list?.Invoke(); return trace; }
                public static int Remove() {
                    Action a = A, b = B, c = C;
                    Action? list = a + b + c + a + b + a;
                    var saved = list;
                    list -= a + b;
                    if (Run(saved) != 123121) return -1;
                    if (list != a + b + c + a) return -2;
                    list -= c + b;
                    return Run(list);
                }
                public static int Duplicates() {
                    Action? list = null;
                    list += A;
                    list += B;
                    list += A;
                    list -= A;
                    return Run(list);
                }
                public static bool Equal() {
                    Action a = A, b = B;
                    Action? empty = null;
                    return a + b == new Action(A) + B && a + b != b + a && a + b != a
                        && empty + a == a && a + empty == a && a - empty == a
                        && empty - a == null && (a + b) - (a + b) == null;
                }
            }
            """, ["Test.Remove=remove", "Test.Duplicates=duplicates", "Test.Equal=equal"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(1231, vm.Call("remove"));
        Assert.Equal(12, vm.Call("duplicates"));
        Assert.Equal(1, vm.Call("equal"));
    }

    [Fact]
    public void RemoveLastOverlappingSubsequence()
    {
        var wasm = Build("Overlap", """
            using System;
            public class Digit {
                int value;
                static int trace;
                void Append() => trace = trace * 10 + value;
                static Action? List(int digits, Action one, Action two) {
                    Action? list = null;
                    while (digits != 0) {
                        list = (digits % 10 == 1 ? one : two) + list;
                        digits /= 10;
                    }
                    return list;
                }
                public static int Remove(int source, int pattern) {
                    Action one = new Digit { value = 1 }.Append;
                    Action two = new Digit { value = 2 }.Append;
                    var remaining = List(source, one, two) - List(pattern, one, two);
                    trace = 0;
                    remaining?.Invoke();
                    return trace;
                }
            }
            """, ["Digit.Remove=remove"]);
        using var vm = new Runtime(wasm);
        // Removing the first 121 in 12121 would leave 21.
        Assert.Equal(12, vm.Call("remove", 12121, 121));
        Assert.Equal(1212, vm.Call("remove", 121212121, 12121));
        Assert.Equal(22, vm.Call("remove", 22121, 121));
        Assert.Equal(112, vm.Call("remove", 111112, 111));
        Assert.Equal(21, vm.Call("remove", 112121, 1121));
        Assert.Equal(121, vm.Call("remove", 121, 12121));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MulticastArgumentsAndLastResult(bool optimize)
    {
        var wasm = Build("Arguments", """
            public struct Pair { public int X; public long Y; }
            public delegate Pair Update(Pair p, ref long total, out int written, int scale = 2);
            public static class Test {
                static int calls;
                static Pair Next() { calls++; return new Pair { X = 3 }; }
                static Pair First(Pair p, ref long total, out int written, int scale) {
                    p.X += 10;
                    total += p.X;
                    written = -1;
                    return p;
                }
                public static long Run() {
                    Update update = First;
                    update += (Pair p, ref long total, out int written, int scale) => {
                        written = p.X;
                        total *= scale;
                        return new Pair { X = p.X, Y = total };
                    };
                    long n = 9_000_000_000L;
                    Pair result = update(Next(), ref n, out int last);
                    if (calls != 1 || last != 3 || result.X != 3 || result.Y != n) return -1;
                    return result.Y;
                }
            }
            """, ["Test.Run=run"], optimize ? [] : ["--no-opt"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(18_000_000_026L, vm.Call("run"));
    }

    [Fact]
    public void CompoundAssignmentThroughConversions()
    {
        var wasm = Build("Conversion", """
            using System;
            struct Handlers {
                public Action? List;
                public static implicit operator Action?(Handlers h) => h.List;
                public static implicit operator Handlers(Action? list) => new() { List = list };
            }
            public class Test {
                static int trace;
                Handlers handlers;
                Handlers Current {
                    get { trace = trace * 10 + 2; return handlers; }
                    set { trace = trace * 10 + 4; handlers = value; }
                }
                Test Receiver() { trace = trace * 10 + 1; return this; }
                Action Reset() { trace = trace * 10 + 3; handlers = default; return Second; }
                static void First() => trace = trace * 10 + 5;
                static void Second() => trace = trace * 10 + 6;
                public static int Run() {
                    var test = new Test();
                    test.handlers.List = First;
                    test.Receiver().Current += test.Reset();
                    test.handlers.List!();
                    test.handlers -= (Action)First;
                    test.handlers.List!();
                    return trace;
                }
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(1234_56_6, vm.Call("run"));
    }

    [Fact]
    public void EventAccessorsAndConditionalInvocation()
    {
        var wasm = Build("Events", """
            using System;
            public interface ISource { event Action<int>? Changed; }
            public class Source : ISource {
                public int Adds, Removes, Arguments;
                event Action<int>? handlers;
                public virtual event Action<int>? Changed {
                    add { Adds++; handlers += value; }
                    remove { Removes++; handlers -= value; }
                }
                public void Fire() => handlers?.Invoke(++Arguments);
            }
            public class Derived : Source {
                public override event Action<int>? Changed {
                    add { base.Changed += value; base.Changed += value; }
                    remove { base.Changed -= value; base.Changed -= value; }
                }
            }
            public static class Test {
                public static int Run() {
                    var source = new Derived();
                    ISource contract = source;
                    int sum = 0;
                    Action<int> handler = x => sum += x;
                    source.Fire();
                    contract.Changed += handler;
                    source.Fire();
                    contract.Changed -= handler;
                    source.Fire();
                    return source.Adds * 1000 + source.Removes * 100 + source.Arguments * 10 + sum;
                }
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(2212, vm.Call("run"));
    }

    [Fact]
    public void StructEventInitializerAndCopy()
    {
        var wasm = Build("StructEvent", """
            using System;
            public struct Signal {
                public event Action<int>? Changed = n => Test.Total += n;
                public Signal() {}
                public void Fire(int n) => Changed?.Invoke(n);
            }
            public static class Test {
                public static int Total;
                public static int Run() {
                    var signal = new Signal();
                    var copy = signal;
                    int observed = 0;
                    Action<int> track = n => observed += n;
                    signal.Changed += track;
                    copy.Fire(1);
                    signal.Fire(2);
                    signal.Changed -= track;
                    signal.Fire(4);
                    default(Signal).Fire(8);
                    return Total * 10 + observed;
                }
            }
            """, ["Test.Run=run"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(72, vm.Call("run"));
    }

    [Fact]
    public void EventChangesAffectNextInvocation()
    {
        var wasm = Build("Snapshot", """
            using System;
            public static class Test {
                static event Action? Changed;
                static int trace;
                static void First() {
                    trace = trace * 10 + 1;
                    Changed -= First;
                    Changed += Third;
                }
                static void Second() => trace = trace * 10 + 2;
                static void Third() => trace = trace * 10 + 3;
                public static void Subscribe() { Changed += First; Changed += Second; }
                public static int Fire() { trace = 0; Changed?.Invoke(); return trace; }
            }
            """, ["Test.Subscribe=subscribe", "Test.Fire=fire"]);
        using var vm = new Runtime(wasm);
        Assert.Equal(0, vm.Call("fire"));
        vm.Call("subscribe");
        vm.Collect();
        Assert.Equal(12, vm.Call("fire"));
        vm.Collect();
        Assert.Equal(23, vm.Call("fire"));
    }

    [Fact]
    public void DelegateLayoutAndNominalHostTypes()
    {
        var wasm = Build("Handles", """
            public delegate int Read();
            public delegate int Other();
            public static class Test {
                public static Read Make(int n) => () => ++n;
                public static int Call(Read f) => f();
                public static int Wrong(Other f) => f();
            }
            """, ["Test.Make=make", "Test.Call=call", "Test.Wrong=wrong"]);
        using var vm = new Runtime(wasm);
        var type = vm.Manifest.GetProperty("types").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "Read");
        Assert.Equal("delegate", type.GetProperty("kind").GetString());
        var layout = type.GetProperty("layout");
        Assert.Equal(12, layout.GetProperty("size").GetInt32());
        Assert.Equal(new[] { 0, 8 }, layout.GetProperty("references").EnumerateArray().Select(r => r.GetInt32()));
        var root = vm.RootNew();
        vm.Call("make", 40, root);
        Assert.Equal(41, vm.Call("call", root));
        vm.Collect();
        Assert.Equal(42, vm.Call("call", root));
        Assert.Throws<TrapException>(() => vm.Call("wrong", root));
    }

    [Theory]
    [InlineData("bind")]
    [InlineData("call")]
    public void NullReceiverAndNullDelegateTrap(string entry)
    {
        var wasm = Build("Nulls", """
            using System;
            public class Test {
                void Handle() {}
                public static void Bind() { Test? item = null; Action f = item!.Handle; }
                public static void Call() { Action? f = null; f!(); }
            }
            """, ["Test.Bind=bind", "Test.Call=call"]);
        using var vm = new Runtime(wasm);
        Assert.Throws<TrapException>(() => vm.Call(entry));
    }

    [Fact]
    public void CrossModuleBindingsWithoutSource()
    {
        var library = Build("Api", """
            using System;
            public delegate T Map<T>(T x);
            public interface IListener { void Add(int n); }
            public class Listener : IListener {
                public int Total;
                public void Add(int n) => Total += n;
            }
            public class Bus {
                public event Action<int>? Changed;
                public void Fire(int n) => Changed?.Invoke(n);
                public static int Twice(int x) => 2 * x;
                public static Func<int, int> Combine(Func<int, int> first) => first + Twice;
                public static Func<int> Counter(int n) => () => ++n;
            }
            """, ["Bus.Counter=counter"], "--library");
        var client = Build("Client", """
            using System;
            public static class Client {
                public static int Call(Func<int> read) => read();
                public static int Events() {
                    var bus = new Bus();
                    var listener = new Listener();
                    IListener target = listener;
                    int sum = 0;
                    bus.Changed += target.Add;
                    bus.Changed += x => sum += x;
                    bus.Fire(3);
                    bus.Changed -= listener.Add;
                    bus.Fire(5);
                    return 10 * listener.Total + sum;
                }
                public static long Methods() {
                    int seen = 0;
                    Func<int, int> first = x => seen += x;
                    var chain = Bus.Combine(first);
                    if (chain(7) != 14 || seen != 7 || chain - Bus.Twice != first) return -1;
                    Map<long> next = x => x + 1;
                    return next(9_000_000_000L);
                }
            }
            """, ["Client.Call=call", "Client.Events=events", "Client.Methods=methods"],
            "--reference", FilePath("Api.ref.dll"));
        using var vm = new Runtime(client, [library]);
        Assert.Equal(38, vm.Call("events"));
        Assert.Equal(9_000_000_001L, vm.Call("methods"));
        var root = vm.RootNew();
        vm.CallModule("Api", "counter", 41, root);
        vm.Collect();
        Assert.Equal(42, vm.Call("call", root));
    }

    [Fact]
    public void IndependentlySpecializedMethodGroups()
    {
        var library = Build("Api", """
            public interface IReader<T> { T Read(); }
            public class Box<T> : IReader<T> {
                public T Value;
                public Box(T value) => Value = value;
                public T Read() => Value;
                public virtual T Get() => Value;
            }
            """, [], "--library", "--publish-source");
        string[] options = ["--library", "--reference", FilePath("Api.ref.dll")];
        var producer = Build("Producer", """
            using System;
            public static class Producer {
                public static Func<int> Bind(Box<int> box) {
                    Func<int> read = box.Read;
                    return read + box.Get;
                }
            }
            """, [], options);
        var consumer = Build("Consumer", """
            using System;
            public static class Consumer {
                public static int Check(Box<int> box, Func<int> both) {
                    IReader<int> reader = box;
                    Func<int> read = reader.Read;
                    if (both != read + box.Get) return -1;
                    var remaining = both - box.Get;
                    if (remaining != box.Read || remaining - reader.Read != null) return -2;
                    box.Value += 2;
                    return remaining!();
                }
            }
            """, [], options);
        var client = Build("Client", """
            public static class Client {
                public static int Run() {
                    var box = new Box<int>(40);
                    return Consumer.Check(box, Producer.Bind(box));
                }
            }
            """, ["Client.Run=run"], "--reference", FilePath("Api.ref.dll"),
            "--reference", FilePath("Producer.ref.dll"), "--reference", FilePath("Consumer.ref.dll"));
        using var vm = new Runtime(client, [producer, consumer, library]);
        Assert.Equal(42, vm.Call("run"));
    }

    [Fact]
    public void PublishedGenericClosuresAndEvents()
    {
        var library = Build("Signals", """
            using System;
            public class Signal<T> {
                public event Action<T>? Changed;
                public void Fire(T value) => Changed?.Invoke(value);
            }
            public static class Factory {
                public static Func<T, Func<T>> Capture<T>() => item => () => item;
            }
            """, [], "--library", "--publish-source");
        var client = Build("Client", """
            public static class Client {
                public static long Run() {
                    var signal = new Signal<long>();
                    long result = 0;
                    signal.Changed += x => result = x;
                    signal.Fire(Factory.Capture<long>()(9_000_000_000L)());
                    return result + Factory.Capture<int>()(42)();
                }
            }
            """, ["Client.Run=run"], "--reference", FilePath("Signals.ref.dll"));
        using var vm = new Runtime(client, [library]);
        Assert.Equal(9_000_000_042L, vm.Call("run"));
    }
}
