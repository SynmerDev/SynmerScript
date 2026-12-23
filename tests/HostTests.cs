using System.Buffers.Binary;
using System.Text.Json;

namespace SynmerScript.Tests;

public class Objects : Scripts
{
    public string Wasm { get; }

    public Objects()
    {
        Wasm = Build("Objects", """
            public class Node {
                public int Value;
                public Node? Next;
                public Node(int n) => Value = n;
                public int Read() => Value;
                public void Set(Node? other) => Next = other;
                public Node? Get() => Next;
                public static int Required(Node n) => n.Value;
                public static uint Raw;
                public static void Save(uint n) => Raw = n;
                public static int Loop(int n) {
                    int i = 0;
                    while (i < n) i++;
                    return i;
                }
            }
            public class Holder {
                public required Node Child;
                public int Read() => Child.Value;
            }
            """, ["Node.new=new", "Node.Read=read", "Node.Set=set", "Node.Get=get", "Node.Required=required",
                "Node.Save=save", "Node.Loop=loop", "Holder.new=holder", "Holder.Read=child"], "--library");
    }
}

public class HostTests(Objects script) : IClassFixture<Objects>
{
    [Fact]
    public void EntryMetadataAndRootResults()
    {
        using var vm = new Runtime(script.Wasm);
        var entries = vm.Manifest.GetProperty("entries");
        var ctor = entries.GetProperty("new");
        Assert.True(ctor.GetProperty("constructor").GetBoolean());
        Assert.False(ctor.GetProperty("instance").GetBoolean());
        Assert.True(ctor.GetProperty("rootResult").GetBoolean());
        Assert.Equal("Node", ctor.GetProperty("result").GetString());
        Assert.Equal("int", ctor.GetProperty("parameters")[0].GetString());
        Assert.Equal([false, true], ctor.GetProperty("handles").Deserialize<bool[]>()!);
        var get = entries.GetProperty("get");
        Assert.True(get.GetProperty("instance").GetBoolean());
        Assert.True(get.GetProperty("rootResult").GetBoolean());
        Assert.Equal([true, true], get.GetProperty("handles").Deserialize<bool[]>()!);
        Assert.Equal("Node.Get()", get.GetProperty("method").GetString());

        var a = vm.RootNew();
        var b = vm.RootNew();
        var result = vm.RootNew();
        Assert.Equal(0u, vm.RootGet(a));
        Assert.Null(vm.Call("new", 7, a));
        Assert.Null(vm.Call("new", 9, b));
        Assert.Null(vm.Call("get", a, result));
        Assert.Equal(0u, vm.RootGet(result));
        vm.Call("set", a, b);
        uint address = vm.RootGet(b);
        Assert.NotEqual(0u, address);
        vm.RootRelease(b);
        vm.Collect();
        Assert.Null(vm.Call("get", a, result));
        Assert.Equal(address, vm.RootGet(result));
        Assert.Equal(9, vm.Call("required", result));
        vm.RootSet(a, address);
        vm.RootSet(result, 0);
        vm.Call("set", a, result);
        vm.Collect();
        Assert.Equal(9, vm.Call("read", a));
    }

    [Fact]
    public void ArgumentErrorsKeepStoreAlive()
    {
        using var vm = new Runtime(script.Wasm);
        using var other = new Runtime(script.Wasm);
        var foreign = other.RootNew();
        Assert.Contains("Unknown entry", Assert.Throws<ArgumentException>(() => vm.Call("link_0")).Message);
        Assert.Throws<ArgumentException>(() => vm.CallModule("objects", "loop", 1));
        Assert.Throws<ArgumentException>(() => vm.Call("loop"));
        Assert.Throws<ArgumentException>(() => vm.Call("loop", (short)1));
        Assert.Throws<ArgumentException>(() => vm.Call("loop", 1L));
        Assert.Throws<ArgumentException>(() => vm.Call("read", 0L));
        Assert.Throws<ArgumentException>(() => vm.Call("new", 1, foreign));
        Assert.Throws<ArgumentException>(() => vm.RootGet(foreign));
        Assert.Throws<ArgumentException>(() => vm.RootRelease(foreign));
        Assert.Equal(12, vm.Call("loop", 12));
        Assert.Equal(0u, other.RootGet(foreign));
    }

    [Theory]
    [InlineData("receiver")]
    [InlineData("required")]
    [InlineData("type")]
    [InlineData("constructor-result")]
    [InlineData("method-result")]
    [InlineData("uninitialized")]
    public void InvalidObjectsTrap(string scenario)
    {
        using var vm = new Runtime(script.Wasm);
        var node = vm.RootNew();
        var empty = vm.RootNew();
        var holder = vm.RootNew();
        vm.Call("new", 1, node);
        vm.Call("holder", holder);
        Assert.Throws<TrapException>(() => scenario switch
        {
            "receiver" => vm.Call("read", empty),
            "required" => vm.Call("required", empty),
            "type" => vm.Call("read", holder),
            "constructor-result" => vm.Call("new", 2, node),
            "method-result" => vm.Call("get", node, node),
            "uninitialized" => vm.Call("child", holder),
            _ => throw new ArgumentException()
        });
        Assert.Throws<ObjectDisposedException>(() => vm.RootGet(node));
    }

    [Theory]
    [InlineData("capacity")]
    [InlineData("double-release")]
    [InlineData("stale")]
    public void RootLifetime(string scenario)
    {
        using var vm = new Runtime(script.Wasm, hostCapacity: 1);
        var first = vm.RootNew();
        vm.Call("new", 10, first);
        if (scenario == "capacity")
            Assert.Throws<TrapException>(() => vm.RootNew());
        else
        {
            vm.RootRelease(first);
            if (scenario == "double-release")
                Assert.Throws<TrapException>(() => vm.RootRelease(first));
            else
            {
                var reused = vm.RootNew();
                Assert.Equal(0u, vm.RootGet(reused));
                Assert.Throws<TrapException>(() => vm.RootGet(first));
            }
        }
        Assert.Throws<ObjectDisposedException>(() => vm.Collect());
    }

    [Fact]
    public void OnlyRootsKeepCyclesAlive()
    {
        using var vm = new Runtime(script.Wasm, workCapacity: 1);
        var a = vm.RootNew();
        var b = vm.RootNew();
        vm.Call("new", 3, a);
        vm.Call("new", 4, b);
        vm.Call("set", a, b);
        vm.Call("set", b, a);
        var saved = vm.Read(vm.StaticBase, 4);
        uint start = vm.RootGet(a);
        vm.Call("save", start);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(saved));
        Assert.Equal(start, BinaryPrimitives.ReadUInt32LittleEndian(vm.Read(vm.StaticBase, 4)));
        vm.RootRelease(b);
        vm.Collect();
        var copy = vm.RootNew();
        vm.Call("get", a, copy);
        Assert.Equal(4, vm.Call("read", copy));
        vm.RootRelease(copy);
        vm.RootRelease(a);
        vm.Collect();
        var fresh = vm.RootNew();
        vm.Call("new", 5, fresh);
        Assert.Equal(start, vm.RootGet(fresh));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(vm.Read(start + 4, 4)));
    }

    [Fact]
    public void WorkCapacityCountsPendingObjects()
    {
        using var vm = new Runtime(script.Wasm, workCapacity: 1);
        var a = vm.RootNew();
        var b = vm.RootNew();
        vm.Call("new", 1, a);
        vm.RootSet(b, vm.RootGet(a));
        vm.Collect();
        vm.RootSet(b, 0);
        vm.Call("new", 2, b);
        Assert.Throws<TrapException>(vm.Collect);
        Assert.Throws<ObjectDisposedException>(() => vm.Call("read", a));
    }

    [Fact]
    public void FuelResetsOnHostCalls()
    {
        using var vm = new Runtime(script.Wasm, fuel: 100_000);
        for (int i = 0; i < 40; i++)
            Assert.Equal(1000, vm.Call("loop", 1000));
        var trap = Assert.Throws<TrapException>(() => vm.Call("loop", int.MaxValue));
        Assert.Equal(TrapCode.OutOfFuel, trap.Type);
        Assert.Throws<ObjectDisposedException>(() => vm.Call("loop", 1));
    }

    [Fact]
    public void ReadAndDispose()
    {
        using var vm = new Runtime(script.Wasm);
        var root = vm.RootNew();
        Assert.Single(vm.Read(32 * 65536 - 1, 1));
        Assert.ThrowsAny<ArgumentException>(() => vm.Read(32 * 65536 - 1, 2));
        Assert.ThrowsAny<ArgumentException>(() => vm.Read(uint.MaxValue, 4));
        vm.Dispose();
        vm.Dispose();
        Assert.Throws<ObjectDisposedException>(() => vm.Call("loop", 1));
        Assert.Throws<ObjectDisposedException>(() => vm.Read(0, 1));
        Assert.Throws<ObjectDisposedException>(vm.Collect);
        Assert.Throws<ObjectDisposedException>(() => vm.RootNew());
        Assert.Throws<ObjectDisposedException>(() => vm.RootSet(root, 0));
        Assert.Throws<ObjectDisposedException>(() => vm.RootRelease(root));
    }

    [Fact]
    public void CliVoidAndHandles()
    {
        var result = script.Host(script.Wasm, "save", "0");
        result.Success();
        Assert.Empty(result.Stdout);
        script.Host(script.Wasm, "read", "0").Failure("object handles");
    }
}
