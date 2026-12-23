using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace SynmerScript.Tests;

public class Packages : Scripts
{
    public string Base { get; }
    public string Layer { get; }
    public string Main { get; }
    public string BaseRef => FilePath("Base.ref.dll");
    public string LayerRef => FilePath("Layer.ref.dll");

    public Packages()
    {
        Base = Build("Base", """
            public class Node {
                struct Secret { public Node? Link; public int Tag; }
                public struct Data { public int X; }
                Secret hidden;
                public int N;
                public static int Value = 10;
                public Node(int n) { hidden.Tag = -1; N = n; }
                public int P { get => N; set => N = value; }
                public virtual int Read() => N;
                public static int Add(int n) => Value + n;
                public static int Add(Data d) => Value + d.X * 2;
                public static int State() => Value;
                static int Private() => 99;
                public static int Divide(int n) => Value / n;
            }
            """, ["Node.State=state", "Node.new=new", "Node.Divide=divide"], "--library");
        Layer = Build("Layer", """
            public class Layer {
                public static int Value = 20;
                public static int State() => Value;
                public static int Apply(Node n, Node.Data data) {
                    n.P += 1;
                    return Node.Add(n.P) + Node.Add(data);
                }
                public static int Divide(int n) => Node.Divide(n);
            }
            """, ["Layer.State=state", "Layer.new=new"], "--library", "--reference", BaseRef);
        Main = Build("Main", """
            public static class Client {
                static int value = 30;
                public static int State() => value;
                public static int Run(int i) {
                    var n = new Node(i);
                    Node.Data d = default;
                    d.X = n.N;
                    int result = Layer.Apply(n, d);
                    Node.Value++;
                    Layer.Value += 2;
                    value += 3;
                    return result * 100 + n.N;
                }
                public static int Divide(int n) => Layer.Divide(n);
            }
            """, ["Client.State=state", "Client.Run=run", "Client.Divide=divide"],
            "--reference", LayerRef, "--reference", BaseRef);
    }
}

public class LinkTests(Packages modules) : Scripts, IClassFixture<Packages>
{
    [Fact]
    public void LibraryAndDependencies()
    {
        var api = Manifest(modules.Base);
        var links = api.GetProperty("links");
        var names = links.EnumerateObject().Select(e => e.Name).ToArray();
        Assert.Contains("M:Node.Add(System.Int32)", names);
        Assert.Contains("M:Node.Add(Node.Data)", names);
        Assert.Contains("M:Node.#ctor(System.Int32)", names);
        Assert.Contains("M:Node.get_P", names);
        Assert.Contains("M:Node.set_P(System.Int32)", names);
        Assert.DoesNotContain("M:Node.Private", names);
        Assert.All(links.EnumerateObject(), e => Assert.StartsWith("link_", e.Value.GetString()));
        var types = api.GetProperty("types");
        Assert.Equal("Node+Data", types[2].GetProperty("metadataName").GetString());
        var layout = types[0].GetProperty("layout");
        Assert.Equal(8, layout.GetProperty("fields")[1].GetProperty("offset").GetInt32());
        Assert.Equal(0, layout.GetProperty("references")[0].GetInt32());
        var deps = Manifest(modules.Main).GetProperty("dependencies");
        Assert.Equal(2, deps.GetArrayLength());
        foreach (var dep in deps.EnumerateArray())
        {
            var path = modules.FilePath(dep.GetProperty("module").GetString() + ".json");
            var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
            Assert.Equal(digest, dep.GetProperty("sha256").GetString());
        }
        string source = Source("Access", "class Access { int F() => Node.Private(); }");
        Compile(source, "--reference", modules.BaseRef).Failure("CS0117");
    }

    [Fact]
    public void SharedDependencyAndSeparateStatics()
    {
        using var engine = new Engine();
        using var main = Module.FromFile(engine, modules.Main);
        foreach (string source in new[] { "env", "synmer:Base", "synmer:Layer" })
            Assert.Single(main.Imports, i => i.ModuleName == source && i.Name == "static_base");
        Assert.Single(main.Imports, i => i.ModuleName == "synmer:Base" && i.Name == "type_1");
        using var vm = new Runtime(modules.Main, [modules.Layer, modules.Base]);
        Assert.Equal(3305, vm.Call("run", 4));
        Assert.Equal(11, vm.CallModule("Base", "state"));
        Assert.Equal(22, vm.CallModule("Layer", "state"));
        Assert.Equal(33, vm.Call("state"));
        Assert.Equal(3505, vm.Call("run", 4));
        var a = vm.RootNew();
        var b = vm.RootNew();
        vm.CallModule("Base", "new", 42, a);
        vm.CallModule("Layer", "new", b);
        var headerA = vm.Read(vm.RootGet(a) - 8, 4);
        var headerB = vm.Read(vm.RootGet(b) - 8, 4);
        Assert.NotEqual(headerA, headerB);
        var cli = Host("--dependency", modules.Base, "--dependency", modules.Layer, modules.Main, "run", "4");
        cli.Success();
        Assert.Equal("3305", cli.Stdout);
    }

    [Fact]
    public void NestedTrapClosesAllModules()
    {
        using var vm = new Runtime(modules.Main, [modules.Base, modules.Layer]);
        var handle = vm.RootNew();
        Assert.Equal(5, vm.Call("divide", 2));
        Assert.Throws<TrapException>(() => vm.Call("divide", 0));
        Assert.Throws<ObjectDisposedException>(() => vm.CallModule("Base", "state"));
        Assert.Throws<ObjectDisposedException>(() => vm.CallModule("Layer", "state"));
        Assert.Throws<ObjectDisposedException>(() => vm.RootGet(handle));
    }

    [Fact]
    public void ReferencesRequireCompleteMatchingSet()
    {
        string src = Source("Other", "class Other {}");
        Compile(src, "--reference", modules.LayerRef).Failure("Missing or mismatched --reference for 'Base'");
        Compile(src, "-o", "base.wasm", "--reference", modules.BaseRef).Failure("Invalid or duplicate module");
        Compile(src, "--reference", modules.BaseRef, "--reference", modules.BaseRef).Failure("Invalid or duplicate module");
        string copy = FilePath("Copy.ref.dll");
        File.Copy(modules.BaseRef, copy);
        Compile(src, "--reference", copy).Failure("Copy.json");
        File.WriteAllText(FilePath("Copy.json"), File.ReadAllText(modules.FilePath("Base.json")) + "\n");
        Compile(src, "--reference", copy, "--reference", modules.LayerRef)
            .Failure("Missing or mismatched --reference for 'Base'");
    }

    [Theory]
    [InlineData("abi", "incompatible manifest")]
    [InlineData("links", "incompatible manifest")]
    [InlineData("digest", "Mismatched reference assembly")]
    [InlineData("module", "Invalid or duplicate module")]
    [InlineData("field", "Layout mismatch")]
    [InlineData("static", "Layout mismatch")]
    [InlineData("method", "Missing script export")]
    [InlineData("virtual", "Virtual method mismatch")]
    public void InconsistentReference(string fault, string reason)
    {
        string copy = FilePath("Copy.ref.dll");
        File.Copy(modules.BaseRef, copy);
        var api = JsonNode.Parse(File.ReadAllBytes(modules.FilePath("Base.json")))!;
        switch (fault)
        {
            case "abi": api["abi"] = 1; break;
            case "links": api.AsObject().Remove("links"); break;
            case "digest": File.AppendAllText(copy, "x"); break;
            case "module": api["module"] = "Wrong"; break;
            case "field": api["types"]![0]!["layout"]!["fields"]![1]!["type"] = "System.Int64"; break;
            case "static": api["statics"]!["fields"]![0]!["name"] = "Node.Missing"; break;
            case "method": api["links"] = new JsonObject(); break;
            case "virtual": api["types"]![0]!["class"]!["methods"]![0]!["signature"] = "(param i64)"; break;
        }
        File.WriteAllText(FilePath("Copy.json"), api.ToJsonString());
        string source = Source("Client", "class C { int F() => Node.State(); }");
        Compile(source, "--reference", copy).Failure(reason);
    }
}
