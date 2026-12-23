using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace SynmerScript.Tests;

public class ModuleTests : Scripts
{
    [Theory]
    [InlineData("No source files", "--wat")]
    [InlineData("Expected a .cs source file", "--other")]
    [InlineData("Expected a .cs source file", "Game.csproj")]
    [InlineData("Missing value", "--export")]
    [InlineData("Output must have a .wasm extension", "-o", "bad.dll", "C.cs")]
    [InlineData("Expected a SynmerScript .ref.dll", "--reference", "Other.dll")]
    public void InvalidCompilerOptions(string reason, params string[] args) => Compile(args).Failure(reason);

    [Fact]
    public void NoInputAndHelp()
    {
        Assert.Equal(1, Compile().Code);
        var help = Compile("--help");
        help.Success();
        Assert.Contains("--library", help.Stdout);
    }

    [Fact]
    public void MissingBinaryen()
    {
        Compile(Source("Tiny", "class C {}"), "--wasm-opt", FilePath("missing-tool")).Failure("Cannot start");
        Assert.False(File.Exists(FilePath("Tiny.wasm")));
    }

    [Fact]
    public void ArtifactIdentityAndFrameMap()
    {
        var wasm = Build("Map", """
            public class Item {}
            public static class Test {
                static byte seed = 17;
                public static int Run(Item? a, Item? b) => seed;
            }
            """, ["Test.Run=run"], "--wat");
        var json = File.ReadAllBytes(FilePath("Map.json"));
        var manifest = Manifest(wasm);
        Assert.Equal(2, manifest.GetProperty("abi").GetInt32());
        Assert.Equal("Map", manifest.GetProperty("module").GetString());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(FilePath("Map.ref.dll")))).ToLowerInvariant(),
            manifest.GetProperty("referenceSha256").GetString());
        Assert.Empty(manifest.GetProperty("dependencies").EnumerateArray());
        Assert.Equal(1, manifest.GetProperty("statics").GetProperty("size").GetInt32());
        Assert.Equal(new byte[] { 17,0,0,0, 0,0,0,0, 4,0,0,0 }, manifest.GetProperty("data").GetBytesFromBase64());

        using var reader = new BinaryReader(File.OpenRead(wasm));
        Assert.Equal(new byte[] { 0,97,115,109, 1,0,0,0 }, reader.ReadBytes(8));
        int matches = 0;
        var stream = reader.BaseStream;
        while (stream.Position < stream.Length)
        {
            int id = reader.ReadByte(), length = reader.Read7BitEncodedInt();
            long end = stream.Position + length;
            Assert.InRange(end, stream.Position, stream.Length);
            if (id == 0 && reader.ReadString() == "synmer")
            {
                matches++;
                Assert.Equal(json.Length, end - stream.Position);
                Assert.Equal(json, reader.ReadBytes(json.Length));
            }
            stream.Position = end;
        }
        Assert.Equal(1, matches);
        string wat = File.ReadAllText(FilePath("Map.wat"));
        Assert.Contains("(import \"env\" \"memory\" (memory 2))", wat);
        Assert.Contains("(call $ss_push (i32.const 8) (i32.const 2)", wat);
        Assert.Contains("(call $ss_pop", wat);
        Assert.Contains("\"ss_root_get\"", wat);
        Assert.DoesNotContain("\"ss_alloc\"", wat);
        Assert.DoesNotContain("\"ss_root_set\"", wat);
        Assert.DoesNotContain("(data ", wat);
        using var vm = new Runtime(wasm, stackBytes: 24);
        var empty = vm.RootNew();
        for (int i = 0; i < 4; i++) Assert.Equal(17, vm.Call("run", empty, empty));
    }

    static int[] Offsets(JsonElement layout) => layout.GetProperty("fields").EnumerateArray()
        .Select(f => f.GetProperty("offset").GetInt32()).ToArray();

    [Fact]
    public void AutoPropertyLayout()
    {
        var wasm = Build("Layout", """
            public class Node {
                public byte Kind;
                public Node? Next { get; set; }
                public short Tag;
                public short Delta { get; } = -2;
                public int Total => Tag + Delta;
                static byte prefix = 1;
                static int Seed { get; } = 43;
                static Node? Head { get; set; }
                public static int Run() {
                    Head = new Node();
                    return prefix + Seed + Head.Total;
                }
            }
            """, ["Node.Run=run"]);
        using var vm = new Runtime(wasm);
        var layout = vm.Manifest.GetProperty("types")[0].GetProperty("layout");
        Assert.Equal([0, 4, 8, 10], Offsets(layout));
        Assert.Equal("<Next>k__BackingField", layout.GetProperty("fields")[1].GetProperty("name").GetString());
        Assert.Equal([4], layout.GetProperty("references").Deserialize<int[]>()!);
        var statics = vm.Manifest.GetProperty("statics");
        Assert.Equal([0, 4, 8], Offsets(statics));
        Assert.Equal([8], statics.GetProperty("references").Deserialize<int[]>()!);
        Assert.Equal(42, vm.Call("run"));
    }

    [Fact]
    public void ViewFrameTracksOnlyOwner()
    {
        var wasm = Build("View", """
            public static class View {
                public static int Length(System.Span<int> items) => items.Length;
            }
            """, [], "--wat", "--library");
        var wat = File.ReadAllText(FilePath("View.wat"));
        Assert.Contains("(call $ss_push (i32.const 12) (i32.const 1)", wat);
        Assert.Contains("(i32.load offset=4 ", wat);
        Assert.Equal(new byte[] { 8, 0, 0, 0 }, Manifest(wasm).GetProperty("data").GetBytesFromBase64());
    }

    [Fact]
    public void EntityLayoutAndLiveBytes()
    {
        var wasm = Build("World", """
            public struct Vector3 { public float X, Y, Z; }
            public struct Link { public int Weight; public Entity? Target; }
            public class Entity {
                public int Id;
                public Vector3 Position;
                public Link Parent;
                public Entity? Owner;
                public Entity(int id, Entity? other) {
                    Id = id;
                    Position.X = 1.5f;
                    Position.Y = -2;
                    Position.Z = 4;
                    Parent.Weight = -9;
                    Parent.Target = other;
                    Owner = this;
                }
            }
            """, ["Entity.new=create"]);
        using var vm = new Runtime(wasm);
        var types = vm.Manifest.GetProperty("types");
        Assert.Equal([1,2,3], types.EnumerateArray().Select(t => t.GetProperty("id").GetInt32()));
        var layout = types[2].GetProperty("layout");
        Assert.Equal("Entity", types[2].GetProperty("metadataName").GetString());
        Assert.Equal("class", types[2].GetProperty("kind").GetString());
        Assert.Equal(28, layout.GetProperty("size").GetInt32());
        Assert.Equal(4, layout.GetProperty("alignment").GetInt32());
        Assert.Equal([0,4,16,24], Offsets(layout));
        Assert.Equal([20,24], layout.GetProperty("references").Deserialize<int[]>()!);
        Assert.Equal(0, vm.Manifest.GetProperty("statics").GetProperty("size").GetInt32());

        var empty = vm.RootNew();
        var parent = vm.RootNew();
        var child = vm.RootNew();
        vm.Call("create", 7, empty, parent);
        vm.Call("create", 8, parent, child);
        uint p = vm.RootGet(parent), r = vm.RootGet(child);
        vm.RootRelease(parent);
        vm.Collect();
        Assert.Equal(0u, r % 8);
        Assert.Equal(r, vm.RootGet(child));
        var bytes = vm.Read(r - 8, 36);
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(bytes));
        Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)));
        var fields = bytes.AsSpan(8);
        Assert.Equal(8, BinaryPrimitives.ReadInt32LittleEndian(fields));
        Assert.Equal(1.5f, BinaryPrimitives.ReadSingleLittleEndian(fields[4..]));
        Assert.Equal(-2f, BinaryPrimitives.ReadSingleLittleEndian(fields[8..]));
        Assert.Equal(4f, BinaryPrimitives.ReadSingleLittleEndian(fields[12..]));
        Assert.Equal(-9, BinaryPrimitives.ReadInt32LittleEndian(fields[16..]));
        Assert.Equal(p, BinaryPrimitives.ReadUInt32LittleEndian(fields[20..]));
        Assert.Equal(r, BinaryPrimitives.ReadUInt32LittleEndian(fields[24..]));
        var other = vm.RootNew();
        vm.Call("create", 9, empty, other);
        Assert.NotEqual(p, vm.RootGet(other));
        Assert.Equal(7, BinaryPrimitives.ReadInt32LittleEndian(vm.Read(p, 4)));
    }

    [Fact]
    public void StaticBytesAndArrayStride()
    {
        var second = Source("Extra", """
            class Other {
                static short tail = -2;
                static Item? root;
                static Pair pair = default;
            }
            """);
        var wasm = Build("Data", """
            using System.Runtime.CompilerServices;
            enum Tag : ushort { Big = 0xfedc }
            struct Pair { public int X; public byte Y; }
            [InlineArray(3)] struct Row { Pair p; }
            class Item {
                const int Ignored = 1;
                public static bool B = true;
                public static sbyte I = -2;
                public static Tag T = Tag.Big;
                public static float F = 1.5f;
                public static readonly double D = -2.5;
                public static long L = -3;
                public static ulong U = 0x1122334455667788;
                public static byte A = 255;
                public static ushort S = 65535;
                public static uint W = 0xaabbccdd;
                public static int Read() => I + A + S + (int)T;
            }
            """, ["Item.Read=read"], second);
        using var vm = new Runtime(wasm);
        var types = vm.Manifest.GetProperty("types");
        Assert.Equal("System.UInt16", types[0].GetProperty("underlying").GetString());
        var row = types[2].GetProperty("layout");
        Assert.Equal(3, row.GetProperty("length").GetInt32());
        Assert.Equal(8, row.GetProperty("stride").GetInt32());
        Assert.Equal(24, row.GetProperty("size").GetInt32());
        Assert.Equal(1, types[3].GetProperty("layout").GetProperty("size").GetInt32());
        var statics = vm.Manifest.GetProperty("statics");
        Assert.Equal(56, statics.GetProperty("size").GetInt32());
        Assert.Equal(8, statics.GetProperty("alignment").GetInt32());
        Assert.Equal([0,1,2,4,8,16,24,32,34,36,40,44,48], Offsets(statics));
        Assert.Equal("Other.root", statics.GetProperty("fields")[11].GetProperty("name").GetString());
        Assert.Equal([44], statics.GetProperty("references").Deserialize<int[]>()!);
        byte[] expected = [
            1,254,220,254, 0,0,192,63, 0,0,0,0,0,0,4,192,
            253,255,255,255,255,255,255,255, 136,119,102,85,68,51,34,17,
            255,0,255,255, 221,204,187,170, 254,255,0,0, 0,0,0,0, 0,0,0,0,0,0,0,0
        ];
        Assert.Equal(expected, vm.Manifest.GetProperty("data").GetBytesFromBase64());
        Assert.Equal(expected, vm.Read(vm.StaticBase, expected.Length));
        Assert.Equal(-2 + 255 + 65535 + 0xfedc, vm.Call("read"));
    }
}
