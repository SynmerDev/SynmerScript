using System.Security.Cryptography;
using System.Text.Json;
using Wasmtime;

namespace SynmerScript.Host;

internal sealed class ScriptModule
{
    public Module Script { get; }
    public JsonElement Manifest { get; }
    public string Name { get; }
    public Dictionary<string, ScriptModule> Dependencies { get; } = [];
    public Dictionary<string, object> Symbols { get; } = [];
    readonly string digest;

    public ScriptModule(Module script, byte[] wasm)
    {
        Script = script;
        var raw = ReadManifest(wasm);
        Manifest = JsonSerializer.Deserialize<JsonElement>(raw);
        Name = Manifest.GetProperty("module").GetString()!;
        if (Manifest.GetProperty("abi").GetInt32() is not (2 or 3 or 4 or 5) || string.IsNullOrEmpty(Name))
            throw new InvalidDataException($"Invalid module name or unsupported ABI in {script.Name}.");
        digest = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
    }

    // Wasmtime has already validated the section bounds and unsigned LEB128 lengths.
    static ReadOnlySpan<byte> ReadManifest(byte[] wasm)
    {
        using var reader = new BinaryReader(new MemoryStream(wasm));
        var stream = reader.BaseStream;
        stream.Position = 8;
        int start = 0, size = 0;
        while (stream.Position < stream.Length)
        {
            byte section = reader.ReadByte();
            int length = reader.Read7BitEncodedInt();
            int end = (int)stream.Position + length;
            if (section == 8) throw new InvalidDataException("Script modules cannot have a start function.");
            if (section == 0 && reader.ReadString() == "synmer")
            {
                if (start != 0) throw new InvalidDataException("Duplicate synmer section.");
                start = (int)stream.Position;
                size = end - start;
            }
            stream.Position = end;
        }
        if (start == 0) throw new InvalidDataException("Missing synmer section.");
        return wasm.AsSpan(start, size);
    }

    public static List<ScriptModule> Order(List<ScriptModule> scripts)
    {
        var modules = scripts.ToDictionary(m => m.Name);
        var visiting = new HashSet<string>();
        var visited = new HashSet<string>();
        var ordered = new List<ScriptModule>();
        Visit(scripts[0]);
        if (ordered.Count != scripts.Count)
            throw new InvalidDataException("Dependencies must be reachable from the main module.");
        return ordered;

        void Visit(ScriptModule item)
        {
            if (visited.Contains(item.Name)) return;
            if (!visiting.Add(item.Name))
                throw new InvalidDataException($"Cyclic dependency on {item.Name}.");
            foreach (var dependency in item.Manifest.GetProperty("dependencies").EnumerateArray())
            {
                string name = dependency.GetProperty("module").GetString()!;
                if (!modules.TryGetValue(name, out var target))
                    throw new InvalidDataException($"Missing dependency {name} for {item.Name}.");
                if (dependency.GetProperty("sha256").GetString() != target.digest)
                    throw new InvalidDataException($"Manifest mismatch for {name} in {item.Name}.");
                Visit(target);
                item.Dependencies.Add("synmer:" + name, target);
            }
            visiting.Remove(item.Name);
            visited.Add(item.Name);
            ordered.Add(item);
        }
    }
}
