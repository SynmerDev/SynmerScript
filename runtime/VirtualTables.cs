using System.Buffers.Binary;
using System.Text.Json;
using Wasmtime;

namespace SynmerScript.Host;

// Built in dependency and base-class order. Wasm retains the function table and interface offsets.
internal sealed class VirtualTables
{
    sealed class Slot(string signature, bool isAbstract = false)
    {
        public string Signature => signature;
        public bool IsAbstract => isAbstract;
        public Function? Target;
        public int? CallbackIndex;

        // One physical function can implement several interface members, so
        // matching generic instantiations can join previously distinct groups.
        Slot? parent;
        string? method;
        public Slot Identity
        {
            get
            {
                var slot = this;
                while (slot.parent is { } next)
                {
                    slot.parent = next.parent ?? next;
                    slot = slot.parent;
                }
                return slot;
            }
        }

        public void Identify(string key, Dictionary<string, Slot> methods)
        {
            var root = Identity;
            if (root.method == key) return;
            if (root.method != null)
                throw new InvalidDataException($"Incompatible delegate target '{key}'.");
            if (methods.TryAdd(key, root)) root.method = key;
            else
            {
                var known = methods[key];
                if (known.Signature != Signature)
                    throw new InvalidDataException($"Incompatible delegate target '{key}'.");
                root.parent = known;
            }
        }

        public void ShareIdentity(Slot other)
        {
            var a = Identity;
            var b = other.Identity;
            if (a != b) a.parent = b;
        }
    }

    readonly record struct Target(int? VirtualSlot, Slot? Direct);
    sealed record ClassTable(int Id, int Start, int Count, SortedDictionary<int, Target[]> Maps);

    readonly Dictionary<(string Module, int LocalId), ClassTable> classes = [];
    readonly Dictionary<(string Module, int LocalId), (int Id, string[] Signatures)> interfaces = [];
    readonly List<Slot> slots = [];
    readonly Dictionary<(ScriptModule, string), Slot> exports = [];

    // Every physical export must resolve and match its signature, including
    // independently emitted implementations sharing a delegate identity.
    Slot Export(ScriptModule owner, string signature, string? name)
    {
        if (name == null) return new(signature, isAbstract: true);
        if (!exports.TryGetValue((owner, name), out var slot))
        {
            slot = new(signature);
            exports.Add((owner, name), slot);
        }
        else if (slot.Signature != signature)
            throw new InvalidDataException($"Incompatible delegate target '{name}'.");
        return slot;
    }

    Slot Callback(ScriptModule module, JsonElement callback)
    {
        var signature = callback.GetProperty("signature").GetString()!;
        var source = callback.GetProperty("source").GetString();
        var owner = source == null ? module : module.Dependencies.GetValueOrDefault(source)
            ?? throw new InvalidDataException($"Undeclared callback dependency '{source}' in {module.Name}.");
        var name = callback.GetProperty("function").GetString()
            ?? throw new InvalidDataException($"Missing callback export in {module.Name}.");
        return Export(owner, signature, name);
    }

    // Interface, class and direct method groups for one implementation must
    // compare equal. A shared export also identifies a target in older manifests.
    public int CallbackMapSize => checked(slots.Count * 4);

    public void WriteCallbackSlots(Span<byte> map)
    {
        for (int i = 0; i < slots.Count; ++i)
        {
            if (slots[i].Identity.CallbackIndex is int index)
                BinaryPrimitives.WriteInt32LittleEndian(map[(i * 4)..], index);
        }
    }

    public void Alias(ScriptModule module, int id, GenericInstances.Alias source)
    {
        var key = (source.Module.Name, source.Id);
        if (classes.TryGetValue(key, out var table)) classes.Add((module.Name, id), table);
        if (interfaces.TryGetValue(key, out var contract)) interfaces.Add((module.Name, id), contract);
        foreach (var (original, local) in source.Functions)
        {
            var slot = exports[(source.Module, original)];
            Export(module, slot.Signature, local).ShareIdentity(slot);
        }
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
            string signature = method.GetProperty("signature").GetString()!;
            if ((uint)index > slots.Count - start || !declared.Add(index))
                throw new InvalidDataException($"Invalid virtual slot in {module.Name}.{localId}.");
            bool append = index == slots.Count - start;
            if (!append && slots[start + index].Signature != signature)
                throw new InvalidDataException($"Incompatible override in {module.Name}.{localId}.");
            var slot = Export(module, signature, method.GetProperty("function").GetString());
            if (append) slots.Add(slot);
            else slots[start + index] = slot;
        }
        int count = slots.Count - start;
        if (info.GetProperty("slotCount").GetInt32() != count)
            throw new InvalidDataException($"Invalid virtual table size in {module.Name}.{localId}.");
        if (!info.GetProperty("isAbstract").GetBoolean())
            for (int i = start; i < slots.Count; ++i)
                if (slots[i].IsAbstract)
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
                    bindings[i++] = new(null, Export(module, signature, function));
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

    public Table Create(Store store, List<ScriptModule> modules)
    {
        // A downstream callback may be the first declaration of an export or
        // the first source of its key. Collect these before resolving dispatch keys.
        var methods = new Dictionary<string, Slot>();
        var callbacks = new List<(ScriptModule Module, int Ordinal, Slot Slot)>();
        foreach (var module in modules)
        {
            if (!module.Manifest.TryGetProperty("callbacks", out var entries)) continue;
            int ordinal = 0;
            foreach (var entry in entries.EnumerateArray())
            {
                var slot = Callback(module, entry);
                if (entry.GetProperty("method").GetString() is { } key) slot.Identify(key, methods);
                callbacks.Add((module, ordinal++, slot));
            }
        }
        foreach (var module in modules)
        {
            if (!module.Manifest.TryGetProperty("dispatchKeys", out var keys)) continue;
            if (keys.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Invalid dispatch keys in {module.Name}.");
            foreach (var entry in keys.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.String || !exports.TryGetValue((module, entry.Name), out var target))
                    throw new InvalidDataException($"Invalid dispatch key for '{entry.Name}' in {module.Name}.");
                target.Identify(entry.Value.GetString()!, methods);
            }
        }

        // Reuse dispatch slots without changing the class or interface layouts.
        for (int i = 0; i < slots.Count; ++i)
            if (!slots[i].IsAbstract) slots[i].Identity.CallbackIndex ??= i;
        foreach (var (module, ordinal, slot) in callbacks)
        {
            int index = slot.Identity.CallbackIndex ??= slots.Count;
            if (index == slots.Count) slots.Add(slot);
            module.Symbols.Add($"callback_{ordinal}", new Global(store, ValueKind.Int32, index, Mutability.Immutable));
        }
        return new(store, TableKind.FuncRef, Function.Null, (uint)slots.Count, (uint)slots.Count);
    }

    public void Bind(Table table, Dictionary<ScriptModule, Instance> instances)
    {
        static string Wasm(ValueKind kind) => kind switch
        {
            ValueKind.Int32 => "i32", ValueKind.Int64 => "i64",
            ValueKind.Float32 => "f32", ValueKind.Float64 => "f64",
            _ => throw new InvalidDataException("Unsupported virtual method signature.")
        };

        foreach (var ((owner, name), slot) in exports)
        {
            var target = instances[owner].GetFunction(name)
                ?? throw new InvalidDataException($"Missing virtual export '{name}'.");
            string signature = string.Concat(target.Parameters.Select(p => $"(param {Wasm(p)})")) +
                string.Concat(target.Results.Select(r => $"(result {Wasm(r)})"));
            if (slot.Signature != signature)
                throw new InvalidDataException($"Invalid virtual signature for '{name}'.");
            slot.Target = target;
        }
        for (int i = 0; i < slots.Count; ++i)
            if (slots[i].Target is { } target) table.SetElement((uint)i, target);
    }
}
