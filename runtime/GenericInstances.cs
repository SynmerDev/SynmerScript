using System.Text.Json;
using System.Text.Json.Nodes;

namespace SynmerScript.Host;

// The first definition in dependency order owns the runtime record. A duplicate
// can use different local type numbers and Wasm export names.
internal sealed class GenericInstances
{
    public int TypeCount { get; }
    public Dictionary<(ScriptModule, int), (ScriptModule Module, int Id)> Aliases { get; } = [];

    public GenericInstances(List<ScriptModule> modules)
    {
        var seen = new Dictionary<string, (ScriptModule Module, int Id, JsonElement Type)>();
        foreach (var module in modules)
        {
            var types = module.Manifest.GetProperty("types");
            TypeCount += types.GetArrayLength();
            if (module.Manifest.GetProperty("abi").GetInt32() < 4) continue;
            foreach (var type in types.EnumerateArray())
            {
                if (!type.TryGetProperty("generic", out var generic) || generic.ValueKind == JsonValueKind.Null) continue;
                string key = generic.GetProperty("key").GetString()!;
                int id = type.GetProperty("id").GetInt32();
                if (seen.TryAdd(key, (module, id, type))) continue;
                var first = seen[key];
                if (first.Module == module || !JsonNode.DeepEquals(Contract(first.Module, first.Type), Contract(module, type)))
                    throw new InvalidDataException($"Conflicting generic instance '{key}' in {first.Module.Name} and {module.Name}.");
                Aliases.Add((module, id), (first.Module, first.Id));
                TypeCount--;
            }
        }
    }

    JsonNode Contract(ScriptModule module, JsonElement type)
    {
        var node = JsonObject.Create(type)!;
        node.Remove("id");
        node["generic"]!.AsObject().Remove("exported");
        if (node["class"] is not JsonObject info) return node;

        void NormalizeReference(JsonNode reference)
        {
            string name = (string)reference["module"]!;
            int id = (int)reference["id"]!;
            var owner = name == module.Name ? module :
                module.Dependencies.GetValueOrDefault("synmer:" + name) ??
                throw new InvalidDataException($"Undeclared type dependency '{name}' in {module.Name}.");
            if (!Aliases.TryGetValue((owner, id), out var canonical)) return;
            reference["module"] = canonical.Module.Name;
            reference["id"] = canonical.Id;
        }

        if (info["base"] is { } parent) NormalizeReference(parent);
        foreach (var method in info["methods"]!.AsArray())
            if (method!["function"] != null) method["function"] = true;
        foreach (var map in info["interfaces"]!.AsArray())
        {
            NormalizeReference(map!["interface"]!);
            foreach (var target in map["targets"]!.AsArray())
                if (target?["function"] != null) target["function"] = true;
        }
        return node;
    }
}
