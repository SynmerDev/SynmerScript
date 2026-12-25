using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SynmerScript.Tests;

public class LoaderTests : Scripts
{
    // A minimal loadable ABI 2 module isolates individual loader checks from the compiler.
    const string Valid = """
        {
          "abi": 2, "module": "M", "dependencies": [], "links": {}, "entries": {},
          "types": [{"id": 1, "layout": {"size": 4, "references": []}}],
          "statics": {"size": 4, "references": [0]}, "data": "AAAAAA=="
        }
        """;

    string ModuleFile(string wat, params string[] manifests)
    {
        var path = FilePath(Path.GetRandomFileName() + ".wasm");
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(Module.ConvertText("(module " + wat + ")"));
        foreach (string manifest in manifests)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(manifest);
            writer.Write((byte)0);
            const string sectionName = "synmer";
            writer.Write7BitEncodedInt(1 + sectionName.Length + bytes.Length);
            writer.Write(sectionName);
            writer.Write(bytes);
        }
        return path;
    }

    [Theory]
    [InlineData("layout")]
    [InlineData("definition")]
    [InlineData("statics")]
    public void ConflictingGenericInstance(string conflict)
    {
        var manifest = JsonNode.Parse(Valid)!;
        manifest["abi"] = 4;
        var type = manifest["types"]![0]!;
        type["generic"] = JsonNode.Parse("""{"key":"Box<int>","definition":"v1","statics":null}""");
        var first = manifest.ToJsonString();
        string dependency = ModuleFile("", first);
        manifest["module"] = "Client";
        manifest["dependencies"]!.AsArray().Add(new JsonObject
        {
            ["module"] = "M",
            ["sha256"] = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(first))).ToLowerInvariant()
        });
        if (conflict == "layout") type["layout"]!["size"] = 8;
        else type["generic"]![conflict] = "changed";
        var main = ModuleFile("", manifest.ToJsonString());
        Assert.Contains("Conflicting generic instance", Assert.Throws<InvalidDataException>(() =>
            new Runtime(main, [dependency])).Message);
    }

    [Fact]
    public void MinimalModuleAndSectionErrors()
    {
        using var vm = new Runtime(ModuleFile("", Valid));
        Assert.Equal("M", vm.ModuleName);
        Assert.Equal(new byte[4], vm.Read(vm.StaticBase, 4));
        Assert.Contains("Missing synmer", Assert.Throws<InvalidDataException>(() => new Runtime(ModuleFile(""))).Message);
        Assert.Contains("Duplicate synmer", Assert.Throws<InvalidDataException>(() =>
            new Runtime(ModuleFile("", Valid, Valid))).Message);
        Assert.Contains("start function", Assert.Throws<InvalidDataException>(() =>
            new Runtime(ModuleFile("(func $f) (start $f)", Valid))).Message);
        Assert.ThrowsAny<JsonException>(() => new Runtime(ModuleFile("", "{")));
        Assert.Throws<FileNotFoundException>(() => new Runtime(FilePath("absent.wasm")));
    }

    [Theory]
    [InlineData("abi", "1", "unsupported ABI")]
    [InlineData("module", "\"\"", "Invalid module name")]
    [InlineData("types", "[{\"id\":0}]", "Invalid type ID")]
    [InlineData("types", "[{\"id\":2}]", "Invalid type ID")]
    [InlineData("types", "[{\"id\":1,\"layout\":{\"size\":4,\"references\":[]}}, {\"id\":1}]", "Invalid type ID")]
    [InlineData("data", "\"AAAA\"", "Invalid static size")]
    [InlineData("data", "\"AQAAAA==\"", "Invalid static root")]
    [InlineData("statics", "{\"size\":4,\"references\":[4]}", "Invalid static root")]
    [InlineData("statics", "{\"size\":4,\"references\":[-4]}", "Invalid static root")]
    [InlineData("links", "{\"M:C.F\":\"link_0\"}", "Missing export")]
    [InlineData("entries", "{\"run\":{\"handles\":[]}}", "Missing export")]
    [InlineData("entries", "{\"f\":{\"handles\":[false]}}", "Invalid signature")]
    public void InvalidManifest(string property, string value, string reason)
    {
        var manifest = JsonNode.Parse(Valid)!;
        manifest[property] = JsonNode.Parse(value);
        string file = ModuleFile("(func (export \"f\"))", manifest.ToJsonString());
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => new Runtime(file)).Message);
    }

    [Theory]
    [InlineData("base", "Invalid base class")]
    [InlineData("size", "Invalid virtual table size")]
    [InlineData("slot", "Invalid virtual slot")]
    [InlineData("abstract", "Unimplemented virtual method")]
    [InlineData("export", "Missing virtual export")]
    [InlineData("signature", "Invalid virtual signature")]
    [InlineData("override", "Incompatible override")]
    public void InvalidVirtualTable(string fault, string reason)
    {
        var manifest = JsonNode.Parse(Valid)!;
        var types = manifest["types"]!.AsArray();
        var info = JsonNode.Parse("""
            {"base":null,"isAbstract":false,"slotCount":1,
             "methods":[{"slot":0,"function":"f","signature":"(param i32)"}]}
            """)!;
        types[0]!["class"] = info;
        var method = info["methods"]![0]!;
        switch (fault)
        {
            case "base": info["base"] = new JsonObject { ["module"] = "M", ["id"] = 1 }; break;
            case "size": info["slotCount"] = 2; break;
            case "slot": method["slot"] = 1; break;
            case "abstract": method["function"] = null; break;
            case "export": method["function"] = "absent"; break;
            case "signature": method["signature"] = "(param i64)"; break;
            case "override":
                var child = types[0]!.DeepClone();
                child["id"] = 2;
                child["class"]!["base"] = new JsonObject { ["module"] = "M", ["id"] = 1 };
                child["class"]!["methods"]![0]!["signature"] = "(param i64)";
                types.Add(child);
                break;
        }
        var wasm = ModuleFile("(func (export \"f\") (param i32))", manifest.ToJsonString());
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => new Runtime(wasm)).Message);
    }

    [Theory]
    [InlineData("order", "Invalid interface slot")]
    [InlineData("unknown", "Invalid interface map")]
    [InlineData("dependency", "Undeclared type dependency")]
    [InlineData("duplicate", "Invalid interface map")]
    [InlineData("count", "Invalid interface map")]
    [InlineData("slot", "Invalid interface target")]
    [InlineData("signature", "Invalid interface target")]
    [InlineData("missing", "Invalid interface target")]
    [InlineData("inherited", "Missing inherited interface target")]
    [InlineData("function", "Invalid virtual signature")]
    public void InvalidInterfaceMap(string fault, string reason)
    {
        var manifest = JsonNode.Parse(Valid)!;
        manifest["abi"] = 3;
        var types = manifest["types"]!.AsArray();
        types[0]!["id"] = 2;
        var info = JsonNode.Parse("""
            {"base":null,"isAbstract":false,"slotCount":1,
             "methods":[{"slot":0,"function":"f","signature":"(param i32)"}],
             "interfaces":[{"interface":{"module":"M","id":1},"targets":[{"slot":0,"function":null}]}]}
            """)!;
        types[0]!["class"] = info;
        types.Insert(0, JsonNode.Parse("""
            {"id":1,"kind":"interface","interfaceMethods":[{"slot":0,"signature":"(param i32)"}]}
            """));
        var method = types[0]!["interfaceMethods"]![0]!;
        var map = info["interfaces"]![0]!;
        var target = map["targets"]![0]!;
        switch (fault)
        {
            case "order": method["slot"] = 1; break;
            case "unknown": map["interface"]!["id"] = 2; break;
            case "dependency": map["interface"]!["module"] = "External"; break;
            case "duplicate": info["interfaces"]!.AsArray().Add(map.DeepClone()); break;
            case "count": map["targets"] = new JsonArray(); break;
            case "slot": target["slot"] = 1; break;
            case "signature": method["signature"] = "(param i64)"; break;
            case "missing": target["slot"] = null; break;
            case "inherited": map["targets"]![0] = null; break;
            case "function": target["slot"] = null; target["function"] = "g"; break;
        }
        var wasm = ModuleFile("(func (export \"f\") (param i32)) (func (export \"g\"))", manifest.ToJsonString());
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => new Runtime(wasm)).Message);
    }

    [Theory]
    [InlineData("source", "Undeclared callback dependency")]
    [InlineData("export", "Missing virtual export")]
    [InlineData("signature", "Invalid virtual signature")]
    [InlineData("conflict", "Incompatible delegate target 'tick'")]
    [InlineData("method", "Incompatible delegate target 'M:C.Tick'")]
    [InlineData("alias", "Missing virtual export 'other'")]
    [InlineData("keys", "Invalid dispatch keys")]
    [InlineData("unknown", "Invalid dispatch key for 'absent'")]
    [InlineData("mismatch", "Incompatible delegate target 'M:C.Other'")]
    public void InvalidDelegateCallback(string fault, string reason)
    {
        var manifest = JsonNode.Parse(Valid)!;
        manifest["abi"] = 5;
        var callback = JsonNode.Parse("""
            {"method":"M:C.Tick","signature":"(param i32)","function":"tick","source":null}
            """)!;
        var callbacks = new JsonArray(callback);
        manifest["callbacks"] = callbacks;
        switch (fault)
        {
            case "source": callback["source"] = "synmer:Unknown"; break;
            case "export": callback["function"] = "absent"; break;
            case "signature": callback["signature"] = "(param i64)"; break;
            case "conflict":
            case "method":
            case "alias":
                var other = callback.DeepClone();
                if (fault != "conflict") other["function"] = "other";
                if (fault != "alias") other["signature"] = "(param i64)";
                callbacks.Add(other);
                break;
            case "keys": manifest["dispatchKeys"] = new JsonArray(); break;
            case "unknown": manifest["dispatchKeys"] = new JsonObject { ["absent"] = "M:C.Tick" }; break;
            case "mismatch": manifest["dispatchKeys"] = new JsonObject { ["tick"] = "M:C.Other" }; break;
        }
        var wasm = ModuleFile("(func (export \"tick\") (param i32))", manifest.ToJsonString());
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => new Runtime(wasm)).Message);
    }

    [Theory]
    [InlineData("synmer", "ss_init")]
    [InlineData("synmer", "ss_interface_type")]
    [InlineData("synmer", "ss_interfaces")]
    [InlineData("synmer", "ss_collect")]
    [InlineData("synmer", "ss_root_new")]
    [InlineData("synmer", "ss_root_release")]
    [InlineData("synmer:Other", "link_0")]
    [InlineData("wasi_snapshot_preview1", "fd_write")]
    [InlineData("math", "pow")]
    public void UnresolvedImports(string source, string name)
    {
        string wasm = ModuleFile($"(import \"{source}\" \"{name}\" (func))", Valid);
        Assert.Contains($"Unresolved import in M: {source}.{name}",
            Assert.Throws<InvalidDataException>(() => new Runtime(wasm)).Message);
    }

    [Theory]
    [InlineData("(import \"env\" \"memory\" (memory 33))")]
    [InlineData("(import \"synmer\" \"ss_alloc\" (func))")]
    [InlineData("(import \"math\" \"sinf\" (func (param f64) (result f64)))")]
    public void IncompatibleImports(string wat)
    {
        var wasm = ModuleFile(wat, Valid);
        Assert.Throws<WasmtimeException>(() => new Runtime(wasm));
    }

    [Fact]
    public void GraphAndDigestChecks()
    {
        var main = JsonNode.Parse(Valid)!;
        main["module"] = "m";
        string dependency = ModuleFile("", Valid);
        string standalone = ModuleFile("", main.ToJsonString());
        Assert.Throws<ArgumentException>(() => new Runtime(dependency, [dependency]));
        Assert.Contains("reachable", Assert.Throws<InvalidDataException>(() =>
            new Runtime(standalone, [dependency])).Message);

        var digest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Valid))).ToLowerInvariant();
        var edge = new { module = "M", sha256 = digest };
        main["dependencies"] = JsonSerializer.SerializeToNode(new[] { edge });
        string wasm = ModuleFile("", main.ToJsonString());
        using var vm = new Runtime(wasm, [dependency]);
        Assert.Equal("m", vm.ModuleName);
        Assert.Contains("Missing dependency", Assert.Throws<InvalidDataException>(() => new Runtime(wasm)).Message);
        string different = ModuleFile("", Valid + "\n");
        Assert.Contains("Manifest mismatch", Assert.Throws<InvalidDataException>(() =>
            new Runtime(wasm, [different])).Message);
        main["dependencies"] = JsonSerializer.SerializeToNode(new[] { edge, edge });
        string duplicate = ModuleFile("", main.ToJsonString());
        Assert.Throws<ArgumentException>(() => new Runtime(duplicate, [dependency]));
    }
}
