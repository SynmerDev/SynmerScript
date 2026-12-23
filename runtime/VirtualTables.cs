using System.Text.Json;
using Wasmtime;

namespace SynmerScript.Host;

// Built in dependency and base-class order. Wasm retains the function table and interface offsets.
internal sealed class VirtualTables
{
    sealed record Slot(ScriptModule Owner, string Signature, string? Export)
    {
        public Function? Target;
    }

    readonly record struct Target(int? VirtualSlot, Slot? Direct);
    sealed record ClassTable(int Id, int Start, int Count, SortedDictionary<int, Target[]> Maps);

    readonly Dictionary<(string Module, int LocalId), ClassTable> classes = [];
    readonly Dictionary<(string Module, int LocalId), (int Id, string[] Signatures)> interfaces = [];
    readonly List<Slot> slots = [];

    public void Alias(ScriptModule module, int id, ScriptModule source, int sourceId)
    {
        var key = (source.Name, sourceId);
        if (classes.TryGetValue(key, out var table)) classes.Add((module.Name, id), table);
        if (interfaces.TryGetValue(key, out var contract)) interfaces.Add((module.Name, id), contract);
    }

    public void RegisterInterface(ScriptModule module, int localId, int globalId, JsonElement methods)
    {
        var signatures = new string[methods.GetArrayLength()];
        int i = 0;
        foreach (var method in methods.EnumerateArray())
        {
            if (method.GetProperty("slot").GetInt32() != i)
                throw new InvalidDataException($"Invalid interface slot in {module.Name}.{localId}.");
            signatures[i++] = method.GetProperty("signature").GetString()!;
        }
        interfaces.Add((module.Name, localId), (globalId, signatures));
    }

    static (string Module, int Id) Resolve(ScriptModule module, JsonElement reference)
    {
        string owner = reference.GetProperty("module").GetString()!;
        if (owner != module.Name && !module.Dependencies.ContainsKey("synmer:" + owner))
            throw new InvalidDataException($"Undeclared type dependency '{owner}' in {module.Name}.");
        return (owner, reference.GetProperty("id").GetInt32());
    }

    public (int Parent, int Start, (int Id, int Offset)[] Offsets) Register(
        ScriptModule module, int localId, int globalId, JsonElement info)
    {
        int start = slots.Count;
        ClassTable? inherited = null;
        var reference = info.GetProperty("base");
        if (reference.ValueKind != JsonValueKind.Null)
        {
            if (!classes.TryGetValue(Resolve(module, reference), out inherited))
                throw new InvalidDataException($"Invalid base class for {module.Name}.{localId}.");
            for (int i = 0; i < inherited.Count; ++i)
                slots.Add(slots[inherited.Start + i]);
        }

        var declared = new HashSet<int>();
        foreach (var method in info.GetProperty("methods").EnumerateArray())
        {
            int index = method.GetProperty("slot").GetInt32();
            var slot = new Slot(module, method.GetProperty("signature").GetString()!, method.GetProperty("function").GetString());
            if ((uint)index > slots.Count - start || !declared.Add(index))
                throw new InvalidDataException($"Invalid virtual slot in {module.Name}.{localId}.");
            if (index == slots.Count - start)
                slots.Add(slot);
            else
            {
                if (slots[start + index].Signature != slot.Signature)
                    throw new InvalidDataException($"Incompatible override in {module.Name}.{localId}.");
                slots[start + index] = slot;
            }
        }
        int count = slots.Count - start;
        if (info.GetProperty("slotCount").GetInt32() != count)
            throw new InvalidDataException($"Invalid virtual table size in {module.Name}.{localId}.");
        if (!info.GetProperty("isAbstract").GetBoolean())
            for (int i = start; i < slots.Count; ++i)
                if (slots[i].Export == null)
                    throw new InvalidDataException($"Unimplemented virtual method in {module.Name}.{localId}.");

        // Inherited maps retain virtual slot numbers until the most-derived overrides are known.
        var maps = InterfaceMaps(module, localId, info, inherited, start, count);
        var offsets = new (int, int)[maps.Count];
        int next = 0;
        foreach (var (id, targets) in maps)
        {
            offsets[next++] = (id, slots.Count - start);
            foreach (var target in targets)
                slots.Add(target.VirtualSlot is int index ? slots[start + index] : target.Direct!);
        }
        classes.Add((module.Name, localId), new(globalId, start, count, maps));
        return (inherited?.Id ?? 0, start, offsets);
    }

    SortedDictionary<int, Target[]> InterfaceMaps(ScriptModule module, int localId, JsonElement info,
        ClassTable? inherited, int start, int count)
    {
        if (!info.TryGetProperty("interfaces", out var mappings) || mappings.GetArrayLength() == 0)
            return inherited?.Maps ?? [];

        var maps = inherited == null ? [] : new SortedDictionary<int, Target[]>(inherited.Maps);
        var implemented = new HashSet<int>();
        foreach (var map in mappings.EnumerateArray())
        {
            var key = Resolve(module, map.GetProperty("interface"));
            var targets = map.GetProperty("targets");
            if (!interfaces.TryGetValue(key, out var contract) || !implemented.Add(contract.Id) ||
                targets.GetArrayLength() != contract.Signatures.Length)
                throw new InvalidDataException($"Invalid interface map in {module.Name}.{localId}.");
            var bindings = new Target[contract.Signatures.Length];
            var parent = inherited?.Maps.GetValueOrDefault(contract.Id);
            int i = 0;
            foreach (var target in targets.EnumerateArray())
            {
                if (target.ValueKind == JsonValueKind.Null)
                {
                    if (parent == null)
                        throw new InvalidDataException($"Missing inherited interface target in {module.Name}.{localId}.");
                    bindings[i] = parent[i];
                    ++i;
                    continue;
                }
                var slot = target.GetProperty("slot");
                string? function = target.GetProperty("function").GetString();
                string signature = contract.Signatures[i];
                if (slot.ValueKind == JsonValueKind.Null && function != null)
                    bindings[i++] = new(null, new Slot(module, signature, function));
                else if (slot.ValueKind == JsonValueKind.Number && function == null &&
                    slot.TryGetInt32(out int index) && (uint)index < count && slots[start + index].Signature == signature)
                    bindings[i++] = new(index, null);
                else
                    throw new InvalidDataException($"Invalid interface target in {module.Name}.{localId}.");
            }
            maps[contract.Id] = bindings;
        }
        return maps;
    }

    public Table Create(Store store) => new(store, TableKind.FuncRef, Function.Null, (uint)slots.Count, (uint)slots.Count);

    public void Bind(Table table, Dictionary<ScriptModule, Instance> instances)
    {
        static string Wasm(ValueKind kind) => kind switch
        {
            ValueKind.Int32 => "i32", ValueKind.Int64 => "i64",
            ValueKind.Float32 => "f32", ValueKind.Float64 => "f64",
            _ => throw new InvalidDataException("Unsupported virtual method signature.")
        };

        for (int i = 0; i < slots.Count; ++i)
        {
            var slot = slots[i];
            if (slot.Export == null) continue;
            if (slot.Target == null)
            {
                var target = instances[slot.Owner].GetFunction(slot.Export)
                    ?? throw new InvalidDataException($"Missing virtual export '{slot.Export}'.");
                string signature = string.Concat(target.Parameters.Select(p => $"(param {Wasm(p)})")) +
                    string.Concat(target.Results.Select(r => $"(result {Wasm(r)})"));
                if (slot.Signature != signature)
                    throw new InvalidDataException($"Invalid virtual signature for '{slot.Export}'.");
                slot.Target = target;
            }
            table.SetElement((uint)i, slot.Target);
        }
    }
}
