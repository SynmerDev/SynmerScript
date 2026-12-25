namespace SynmerScript.Tests;

public class RuntimeAbiTests : IDisposable
{
    readonly Engine engine = new();
    readonly Store store;
    readonly Memory memory;
    readonly Instance runtime;

    public RuntimeAbiTests()
    {
        store = new Store(engine);
        memory = new Memory(store, 2, 3);
        using var module = Module.FromFile(engine, Path.Combine(AppContext.BaseDirectory, "synmer.wasm"));
        runtime = new Instance(store, module, memory);
    }

    public void Dispose()
    {
        store.Dispose();
        engine.Dispose();
    }

    object? Call(string export, params ValueBox[] args) => runtime.GetFunction(export)!.Invoke(args);
    void Init(int types = 1, int stack = 64) => Call("ss_init", types, 4, 4, stack, 3);
    int Reserve(int bytes) => (int)Call("ss_reserve", bytes)!;
    void Type(int id, int size) => Call("ss_type", id, size, 0, 0, 0, 0);
    int Alloc(int id = 1) => (int)Call("ss_alloc", id)!;
    long Root(int address)
    {
        long handle = (long)Call("ss_root_new")!;
        Call("ss_root_set", handle, address);
        return handle;
    }

    [Fact]
    public void DelegateListSharing()
    {
        Init();
        int offsets = Reserve(8);
        memory.WriteInt32(offsets, 0);
        memory.WriteInt32(offsets + 4, 8);
        Call("ss_type", 1, 12, 2, offsets, 0, 0);
        Call("ss_start");
        int Handler(int index)
        {
            int node = Alloc();
            memory.WriteInt32(node + 4, index);
            Root(node);
            return node;
        }
        int a = Handler(1), b = Handler(2), c = Handler(3);
        int bc = (int)Call("ss_delegate_combine", b, c)!;
        long list = Root(bc);
        int abc = (int)Call("ss_delegate_combine", a, bc)!;
        Call("ss_root_set", list, abc);
        Call("ss_collect");
        Assert.Equal(bc, memory.ReadInt32(abc + 8));
        Assert.Equal(bc, Call("ss_delegate_remove", abc, a));
        Assert.Equal(bc, Call("ss_delegate_remove", bc, a));
        Assert.Equal(0, Call("ss_delegate_remove", abc, abc));
        int ac = (int)Call("ss_delegate_remove", abc, b)!;
        Assert.NotEqual(abc, ac);
        Assert.Equal(c, memory.ReadInt32(ac + 8));
        Assert.Equal(bc, memory.ReadInt32(abc + 8));
    }

    [Theory]
    [InlineData("ss_delegate_combine")]
    [InlineData("ss_delegate_remove")]
    public void DelegateTypeMismatch(string operation)
    {
        Init(types: 2);
        Type(1, 12);
        Type(2, 12);
        Call("ss_start");
        int a = Alloc(1), b = Alloc(2);
        Root(a);
        Root(b);
        Assert.Throws<TrapException>(() => Call(operation, a, b));
    }

    [Fact]
    public void ClassChainAndTableOffsets()
    {
        Init(types: 3);
        Type(1, 4);
        Call("ss_type", 2, 8, 0, 0, 1, 5);
        Call("ss_type", 3, 8, 0, 0, 2, 11);
        Call("ss_start");
        int leaf = Alloc(3);
        Assert.Equal(1, Call("ss_is", leaf, 1));
        Assert.Equal(1, Call("ss_is", leaf, 3));
        Assert.Equal(0, Call("ss_is", Alloc(2), 3));
        Assert.Equal(0, Call("ss_is", 0, 1));
        Assert.Equal(11, Call("ss_vtable", leaf));
        Assert.Throws<TrapException>(() => Call("ss_vtable", 0));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("allocate")]
    [InlineData("late")]
    public void InterfaceOffsetsAndTraps(string error)
    {
        Init(types: 4);
        for (int i = 1; i <= 3; ++i) Call("ss_interface_type", i);
        Call("ss_type", 4, 4, 0, 0, 0, 11);
        int pairs = (int)Call("ss_interfaces", 4, 2)!;
        memory.WriteInt32(pairs, 1);
        memory.WriteInt32(pairs + 4, 0);
        memory.WriteInt32(pairs + 8, 3);
        memory.WriteInt32(pairs + 12, 5);
        Call("ss_start");
        int item = Alloc(4);
        Assert.Equal(1, Call("ss_is", item, 1));
        Assert.Equal(0, Call("ss_is", item, 2));
        Assert.Equal(1, Call("ss_is", item, 3));
        Assert.Equal(0, Call("ss_is", 0, 1));
        Assert.Equal(11, Call("ss_interface", item, 1));
        Assert.Equal(16, Call("ss_interface", item, 3));
        switch (error)
        {
            case "missing": Assert.Throws<TrapException>(() => Call("ss_interface", item, 2)); break;
            case "null": Assert.Throws<TrapException>(() => Call("ss_interface", 0, 1)); break;
            case "allocate": Assert.Throws<TrapException>(() => Alloc(1)); break;
            case "late": Assert.Throws<TrapException>(() => Call("ss_interfaces", 4, 1)); break;
        }
    }

    [Theory]
    [InlineData(2, 4)]
    [InlineData(1, 2)]
    public void InvalidBaseLayout(int parent, int size)
    {
        Init(types: 2);
        Type(1, 4);
        Assert.Throws<TrapException>(() => Call("ss_type", 2, size, 0, 0, parent, 0));
    }

    [Theory]
    [InlineData("init-twice")]
    [InlineData("fixed-overflow")]
    [InlineData("address-overflow")]
    [InlineData("bad-pages")]
    [InlineData("early-alloc")]
    [InlineData("missing-type")]
    [InlineData("duplicate-type")]
    [InlineData("empty-type")]
    [InlineData("bad-type")]
    [InlineData("start-twice")]
    [InlineData("late-reserve")]
    [InlineData("late-type")]
    [InlineData("bad-alloc")]
    public void PhaseAndCapacityChecks(string scenario)
    {
        if (scenario == "fixed-overflow")
        {
            Assert.Throws<TrapException>(() => Init(stack: 65536));
            return;
        }
        if (scenario == "bad-pages")
        {
            Assert.Throws<TrapException>(() => Call("ss_init", 1, 4, 4, 64, 1));
            return;
        }
        Init();
        switch (scenario)
        {
            case "init-twice": Assert.Throws<TrapException>(() => Init()); return;
            case "address-overflow": Assert.Throws<TrapException>(() => Reserve(-1)); return;
            case "early-alloc": Assert.Throws<TrapException>(() => Alloc()); return;
            case "missing-type": Assert.Throws<TrapException>(() => Call("ss_start")); return;
            case "empty-type": Assert.Throws<TrapException>(() => Type(1, 0)); return;
            case "bad-type": Assert.Throws<TrapException>(() => Type(2, 4)); return;
        }
        Type(1, 4);
        if (scenario == "duplicate-type")
        {
            Assert.Throws<TrapException>(() => Type(1, 4));
            return;
        }
        Call("ss_start");
        switch (scenario)
        {
            case "start-twice": Assert.Throws<TrapException>(() => Call("ss_start")); break;
            case "late-reserve": Assert.Throws<TrapException>(() => Reserve(1)); break;
            case "late-type": Assert.Throws<TrapException>(() => Type(1, 4)); break;
            case "bad-alloc": Assert.Throws<TrapException>(() => Alloc(0)); break;
            default: throw new ArgumentException();
        }
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(0, 8)]
    [InlineData(0, -4)]
    [InlineData(1, 0)]
    [InlineData(-8, 0)]
    [InlineData(8, 0)]
    public void InvalidOffsetTable(int delta, int offset)
    {
        Init();
        int table = Reserve(8);
        memory.WriteInt32(table, offset);
        Assert.Throws<TrapException>(() => Call("ss_type", 1, 8, 1, table + delta, 0, 0));
    }

    [Fact]
    public void StaticAndFrameRoots()
    {
        Init();
        Type(1, 8);
        int area = Reserve(9);
        int table = Reserve(4);
        Assert.Equal(0, area % 8);
        Assert.Equal(area + 16, table);
        Assert.Equal(new byte[9], memory.GetSpan(area, 9).ToArray());
        memory.WriteInt32(table, 4);
        Call("ss_static_roots", area, 1, table);
        Call("ss_start");
        int frame = (int)Call("ss_push", 8, 1, table)!;
        int first = Alloc(), second = Alloc();
        memory.WriteInt32(area + 4, first);
        memory.WriteInt32(frame + 4, second);
        Call("ss_collect");
        Assert.Equal(second + 16, Alloc());
        Call("ss_pop", frame);
        Call("ss_collect");
        Assert.Equal(second, Alloc());
        memory.WriteInt32(area + 4, 0);
        Call("ss_collect");
        Assert.Equal(first, Alloc());
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("order")]
    [InlineData("capacity")]
    [InlineData("map")]
    public void FrameDiscipline(string error)
    {
        Init(stack: 56);
        Type(1, 4);
        int table = Reserve(4);
        memory.WriteInt32(table, 4);
        Call("ss_start");
        if (error == "empty")
        {
            Assert.Throws<TrapException>(() => Call("ss_pop", 0));
            return;
        }
        if (error == "map")
        {
            Assert.Throws<TrapException>(() => Call("ss_push", 7, 1, table));
            return;
        }
        int a = (int)Call("ss_push", 1, 0, 0)!;
        int b = (int)Call("ss_push", 9, 0, 0)!;
        Assert.Equal(0, a % 8);
        Assert.Equal(a + 24, b);
        memory.WriteInt32(b, 123);
        Call("ss_pop", b);
        Assert.Equal(b, Call("ss_push", 9, 0, 0));
        Assert.Equal(0, memory.ReadInt32(b));
        if (error == "order")
            Assert.Throws<TrapException>(() => Call("ss_pop", a));
        else
            Assert.Throws<TrapException>(() => Call("ss_push", 1, 0, 0));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L << 32 | 4L)]
    [InlineData(2L << 32)]
    [InlineData(1L << 32)]
    public void HandleBits(long invalid)
    {
        Init();
        Type(1, 1);
        Call("ss_start");
        long first = Root(Alloc());
        Assert.Equal(1L << 32, first);
        Call("ss_root_release", first);
        Assert.Equal(3L << 32, Call("ss_root_new"));
        Assert.Throws<TrapException>(() => Call("ss_root_get", invalid));
    }

    [Fact]
    public void CoalescingAndFirstFit()
    {
        Init(types: 3);
        Type(1, 8);
        Type(2, 16);
        Type(3, 24);
        Call("ss_start");
        int a = Alloc(), b = Alloc();
        int guard = Alloc();
        Root(guard);
        int c = Alloc(3);
        Root(Alloc());
        Assert.Equal(a + 16, b);
        Assert.Equal(b + 16, guard);
        memory.WriteInt32(a, 123);
        memory.WriteInt32(c, 456);
        Call("ss_collect");

        // Two 16-byte blocks coalesce. An 8-byte remainder cannot form a free block.
        Assert.Equal(a, Alloc(2));
        Assert.Equal(32, memory.ReadInt32(a - 4));
        Assert.Equal(2, memory.ReadInt32(a - 8));
        Assert.Equal(new byte[16], memory.GetSpan(a, 16).ToArray());
        Assert.Equal(c, Alloc());
        Assert.Equal(16, memory.ReadInt32(c - 4));
        Assert.Equal(0, memory.ReadInt32(c));
        Assert.Equal(c + 16, Alloc());
    }

    [Fact]
    public void CollectBeforeGrowthAndEnforcePageLimit()
    {
        Init();
        Type(1, 60000);
        Call("ss_start");
        int a = Alloc();
        memory.WriteInt32(a, 100);
        Assert.Equal(a, Alloc());
        Assert.Equal(0, memory.ReadInt32(a));
        Assert.Equal(2, memory.GetSize());
        long handle = Root(a);
        memory.WriteInt32(a, 101);
        int b = Alloc();
        Assert.Equal(3, memory.GetSize());
        Assert.Equal(a, Call("ss_root_get", handle));
        Assert.Equal(101, memory.ReadInt32(a));
        Call("ss_collect");
        Assert.Equal(3, memory.GetSize());
        Assert.Equal(b, Alloc());
        Root(b);
        Assert.Throws<TrapException>(() => Alloc());
    }
}
