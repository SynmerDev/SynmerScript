using System.Text.Json;
using System.Text.Json.Nodes;

namespace SynmerScript.Host;

// The first definition in dependency order owns the runtime record. A duplicate
// can use different local type numbers and Wasm export names.
internal sealed class GenericInstances
{
    public readonly record struct Alias(ScriptModule Module, int Id, (string Original, string Local)[] Functions);

    public int TypeCount { get; }
    public Dictionary<(ScriptModule, int), Alias> Aliases { get; } = [];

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
                var original = new List<string>();
                var local = new List<string>();
                if (first.Module == module || !JsonNode.DeepEquals(
                    Contract(first.Module, first.Type, original), Contract(module, type, local)))
                    throw new InvalidDataException($"Conflicting generic instance '{key}' in {first.Module.Name} and {module.Name}.");
                Aliases.Add((module, id), new(first.Module, first.Id, original.Count == 0 ? [] : original.Zip(local).ToArray()));
                TypeCount--;
            }
        }
    }

    JsonNode Contract(ScriptModule module, JsonElement type, List<string> functions)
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

        // Matching contracts pair concrete exports in declaration order, even
        // when the modules use different names for the same implementation.
        void NormalizeFunction(JsonNode? member)
        {
            if (member?["function"] is not { } name) return;
            functions.Add(name.GetValue<string>());
            member["function"] = true;
        }

        if (info["base"] is { } parent) NormalizeReference(parent);
        foreach (var method in info["methods"]!.AsArray())
            NormalizeFunction(method);
        foreach (var map in info["interfaces"]!.AsArray())
        {
            NormalizeReference(map!["interface"]!);
            foreach (var target in map["targets"]!.AsArray())
                NormalizeFunction(target);
        }
        return node;
    }
}
