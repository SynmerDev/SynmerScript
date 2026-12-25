using System.Buffers.Binary;
using System.Text.Json;
using Wasmtime;

namespace SynmerScript.Host;

public sealed class Root
{
    internal object Owner { get; }
    internal long Handle { get; }

    internal Root(object owner, long handle) => (Owner, Handle) = (owner, handle);
}

public sealed class Runtime : IDisposable
{
    readonly Engine engine;
    readonly Store store;
    readonly Memory memory;
    readonly Instance runtime;
    readonly ulong? fuel;
    readonly object owner = new();
    readonly Dictionary<(string Module, string Alias), (Function Function, bool[] Handles)> entries = [];
    bool disposed;

    public JsonElement Manifest { get; }
    public uint StaticBase { get; }
    public string ModuleName { get; }

    public Runtime(string module, IEnumerable<string>? dependencies = null, string? runtimePath = null,
        int initialPages = 32, int maxPages = 256, int stackBytes = 1 << 20,
        int hostCapacity = 256, int workCapacity = 16384, ulong? fuel = 100_000_000)
    {
        this.fuel = fuel;
        engine = new Engine(new Config().WithFuelConsumption(fuel.HasValue));
        store = new Store(engine);
        var compiled = new List<Module>();
        try
        {
            var scripts = new List<ScriptModule>();
            foreach (var path in (dependencies ?? []).Prepend(module))
            {
                byte[] wasm = File.ReadAllBytes(path);
                var script = Module.FromBytes(engine, path, wasm);
                compiled.Add(script);
                scripts.Add(new(script, wasm));
            }
            var ordered = ScriptModule.Order(scripts);
            Manifest = scripts[0].Manifest;
            ModuleName = scripts[0].Name;

            if (fuel is ulong budget) store.Fuel = budget;
            memory = new Memory(store, initialPages, maxPages);
            using var rt = Module.FromFile(engine, runtimePath ?? Path.Combine(AppContext.BaseDirectory, "synmer.wasm"));
            runtime = new Instance(store, rt, memory);
            Export(runtime, "_initialize").Invoke();
            var generics = new GenericInstances(ordered);
            Export(runtime, "ss_init").Invoke(generics.TypeCount, hostCapacity, workCapacity, stackBytes, maxPages);
            int globalId = 0;
            var tables = new VirtualTables();
            foreach (var item in ordered)
            {
                int address = Register(item, ref globalId, tables, generics);
                if (item == scripts[0]) StaticBase = (uint)address;
            }
            Link(ordered, tables);
            Export(runtime, "ss_start").Invoke();
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            foreach (var script in compiled) script.Dispose();
        }
    }

    static Function Export(Instance instance, string name) => instance.GetFunction(name)
        ?? throw new InvalidDataException($"Missing export '{name}'.");

    int Register(ScriptModule item, ref int globalId, VirtualTables tables, GenericInstances generics)
    {
        var reserve = Export(runtime, "ss_reserve");
        int Reserve(int bytes) => (int)reserve.Invoke(bytes)!;
        int Offsets(JsonElement offsets)
        {
            int count = offsets.GetArrayLength();
            if (count == 0) return 0;
            int bytes = checked(count * 4);
            int address = Reserve(bytes);
            var table = memory.GetSpan((uint)address, bytes);
            foreach (var offset in offsets.EnumerateArray())
            {
                BinaryPrimitives.WriteInt32LittleEndian(table, offset.GetInt32());
                table = table[4..];
            }
            return address;
        }

        Global Constant(int value) => new(store, ValueKind.Int32, value, Mutability.Immutable);
        var types = item.Manifest.GetProperty("types");
        var register = Export(runtime, "ss_type");
        var registerInterface = Export(runtime, "ss_interface_type");
        var reserveInterfaces = Export(runtime, "ss_interfaces");
        foreach (var type in types.EnumerateArray())
        {
            int id = type.GetProperty("id").GetInt32();
            if (id < 1 || id > types.GetArrayLength() || item.Symbols.ContainsKey($"type_{id}"))
                throw new InvalidDataException($"Invalid type ID {id} in {item.Name}.");
            if (generics.Aliases.TryGetValue((item, id), out var source))
            {
                item.Symbols.Add($"type_{id}", source.Module.Symbols[$"type_{source.Id}"]);
                if (source.Module.Symbols.TryGetValue($"generic_static_{source.Id}", out var shared))
                    item.Symbols.Add($"generic_static_{id}", shared);
                tables.Alias(item, id, source);
                continue;
            }
            item.Symbols.Add($"type_{id}", Constant(++globalId));
            if (type.TryGetProperty("generic", out var generic) && generic.ValueKind == JsonValueKind.Object &&
                generic.GetProperty("statics") is { ValueKind: JsonValueKind.Object } storage)
                RegisterStorage($"generic_static_{id}", storage.GetProperty("layout"), storage.GetProperty("data"));
            if (type.TryGetProperty("kind", out var kind) && kind.GetString() == "interface")
            {
                tables.RegisterInterface(item, id, globalId, type.GetProperty("interfaceMethods"));
                registerInterface.Invoke(globalId);
                continue;
            }
            var layout = type.GetProperty("layout");
            var refs = layout.GetProperty("references");
            var (parent, start, interfaces) = type.TryGetProperty("class", out var info) && info.ValueKind != JsonValueKind.Null
                ? tables.Register(item, id, globalId, info) : (0, 0, Array.Empty<(int Id, int Offset)>());
            register.Invoke(globalId, layout.GetProperty("size").GetInt32(), refs.GetArrayLength(), Offsets(refs), parent, start);
            if (interfaces.Length > 0)
            {
                int pairs = (int)reserveInterfaces.Invoke(globalId, interfaces.Length)!;
                var table = memory.GetSpan((uint)pairs, checked(interfaces.Length * 8));
                foreach (var (contract, offset) in interfaces)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(table, contract);
                    BinaryPrimitives.WriteInt32LittleEndian(table[4..], offset);
                    table = table[8..];
                }
            }
        }

        return RegisterStorage("static_base", item.Manifest.GetProperty("statics"), item.Manifest.GetProperty("data"));

        int RegisterStorage(string symbol, JsonElement statics, JsonElement initial)
        {
            int size = statics.GetProperty("size").GetInt32();
            var roots = statics.GetProperty("references");
            var data = initial.GetBytesFromBase64();
            if ((uint)size > data.Length) throw new InvalidDataException($"Invalid static size in {item.Name}.");
            foreach (var root in roots.EnumerateArray())
            {
                int offset = root.GetInt32();
                if (offset < 0 || offset > size - 4 || BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset)) != 0)
                    throw new InvalidDataException($"Invalid static root in {item.Name}.");
            }
            int address = Reserve(data.Length);
            data.CopyTo(memory.GetSpan((uint)address, data.Length));
            item.Symbols.Add(symbol, Constant(address));
            if (roots.GetArrayLength() > 0)
                Export(runtime, "ss_static_roots").Invoke(address, roots.GetArrayLength(), Offsets(roots));
            return address;
        }
    }

    void Link(List<ScriptModule> ordered, VirtualTables tables)
    {
        var functions = tables.Create(store, ordered);
        Global? callbackSlots = null;
        var instances = new Dictionary<ScriptModule, Instance>();
        var imports = new Dictionary<(string, string), object>
        {
            [("env", "memory")] = memory,
            [("env", "functions")] = functions
        };
        foreach (string name in new[] { "ss_alloc", "ss_push", "ss_pop", "ss_root_get", "ss_root_set", "ss_is", "ss_vtable", "ss_interface",
            "ss_delegate_combine", "ss_delegate_remove", "ss_delegate_equal" })
            imports.Add(("synmer", name), Export(runtime, name));

        foreach (var item in ordered)
        {
            object Resolve(Import import)
            {
                string source = import.ModuleName, name = import.Name;
                if (imports.TryGetValue((source, name), out var value)) return value;
                if (source == "math" && name is "sinf" or "cosf" or "tanf" or "asinf" or "acosf" or "atanf" or "atan2f"
                    or "sincosf" or "sinhf" or "coshf" or "tanhf" or "asinhf" or "acoshf" or "atanhf" or "cbrtf"
                    or "expf" or "logf" or "log2f" or "log10f" or "log_base" or "powf" or "scalbnf" or "fmaf"
                    or "remainderf" or "round_digits_mode")
                    return imports[(source, name)] = Export(runtime, name);
                if (source == "env" && name == "callback_slots")
                    return callbackSlots ??= RegisterCallbackSlots();
                if (source == "env" && item.Symbols.TryGetValue(name, out value)) return value;
                if (item.Dependencies.TryGetValue(source, out var target) && target.Symbols.TryGetValue(name, out value))
                    return value;
                throw new InvalidDataException($"Unresolved import in {item.Name}: {source}.{name}");
            }

            var instance = new Instance(store, item.Script, item.Script.Imports.Select(Resolve).ToArray());
            instances.Add(item, instance);
            foreach (var link in item.Manifest.GetProperty("links").EnumerateObject())
            {
                string name = link.Value.GetString()!;
                item.Symbols.Add(name, Export(instance, name));
            }
            foreach (var entry in item.Manifest.GetProperty("entries").EnumerateObject())
            {
                var function = Export(instance, entry.Name);
                var handles = entry.Value.GetProperty("handles").Deserialize<bool[]>();
                if (handles == null || handles.Length != function.Parameters.Count)
                    throw new InvalidDataException($"Invalid signature for {item.Name}.{entry.Name}.");
                entries.Add((item.Name, entry.Name), (function, handles));
            }
        }
        tables.Bind(functions, instances);

        Global RegisterCallbackSlots()
        {
            int bytes = tables.CallbackMapSize;
            int address = (int)Export(runtime, "ss_reserve").Invoke(bytes)!;
            tables.WriteCallbackSlots(memory.GetSpan((uint)address, bytes));
            return new(store, ValueKind.Int32, address, Mutability.Immutable);
        }
    }

    object? InvokeRuntime(string name, params ValueBox[] arguments)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return Invoke(Export(runtime, name), arguments);
    }

    object? Invoke(Function function, ValueBox[] arguments)
    {
        if (fuel is ulong budget) store.Fuel = budget;
        try { return function.Invoke(arguments); }
        catch (WasmtimeException)
        {
            Dispose();
            throw;
        }
    }

    long Handle(Root root) => root?.Owner == owner ? root.Handle
        : throw new ArgumentException("Expected a root from this runtime.");

    internal (Function Function, bool[] Handles) Entry(string module, string alias)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return entries.TryGetValue((module, alias), out var entry) ? entry
            : throw new ArgumentException($"Unknown entry {module}.{alias}.");
    }

    public object? Call(string entry, params object[] arguments) => CallModule(ModuleName, entry, arguments);

    public object? CallModule(string module, string entry, params object[] arguments)
    {
        var (function, handles) = Entry(module, entry);
        if (arguments.Length != handles.Length) throw new ArgumentException($"Expected {handles.Length} arguments.");
        var values = new ValueBox[arguments.Length];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = (handles[i], function.Parameters[i], arguments[i]) switch
            {
                (true, ValueKind.Int64, Root root) => (ValueBox)Handle(root),
                (false, ValueKind.Int32, int n) => n,
                (false, ValueKind.Int32, uint n) => (int)n,
                (false, ValueKind.Int64, long n) => n,
                (false, ValueKind.Int64, ulong n) => (long)n,
                (false, ValueKind.Float32, float n) => n,
                (false, ValueKind.Float64, double n) => n,
                _ => throw new ArgumentException($"Invalid argument {i + 1} for {module}.{entry}.")
            };
        }
        return Invoke(function, values);
    }

    public void Collect() => InvokeRuntime("ss_collect");
    public Root RootNew() => new(owner, (long)InvokeRuntime("ss_root_new")!);
    public uint RootGet(Root root) => (uint)(int)InvokeRuntime("ss_root_get", Handle(root))!;
    public void RootSet(Root root, uint reference) => InvokeRuntime("ss_root_set", Handle(root), (int)reference);
    public void RootRelease(Root root) => InvokeRuntime("ss_root_release", Handle(root));

    public byte[] Read(uint offset, int size)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return memory.GetSpan(offset, size).ToArray();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        store.Dispose();
        engine.Dispose();
    }
}
