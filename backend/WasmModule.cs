using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;

namespace SynmerScript;

internal sealed partial class WasmModule
{
    public Compiler Compiler { get; }
    readonly Dictionary<INamedTypeSymbol, TypeDefinition> definitions = new(SymbolEqualityComparer.Default);
    readonly List<TypeDefinition> types = [];
    readonly Dictionary<IMethodSymbol, VirtualMethod> virtuals = new(SymbolEqualityComparer.Default);
    readonly Dictionary<string, string> signatures = [];
    readonly Dictionary<(string Source, string Name), string> globals = [];
    readonly Dictionary<IMethodSymbol, (string Source, string Name, string Id)> imports = new(SymbolEqualityComparer.Default);
    readonly Dictionary<string, string> functionExports = [];
    readonly Dictionary<string, string> links = [];
    readonly HashSet<string> runtime = [];
    readonly Dictionary<string, object> entries = [];
    readonly MemoryStream data = new();

    readonly bool library;

    public WasmModule(Compiler compiler, bool library)
    {
        Compiler = compiler;
        this.library = library;
        foreach (var (type, definition) in compiler.Layouts.ImportedTypes)
        {
            definitions.Add(type, definition);
            bool contract = type.TypeKind == TypeKind.Interface;
            if (!contract && definition.Class is not { SlotCount: > 0 }) continue;
            var entries = contract ? definition.InterfaceMethods! : definition.Class!.Methods;
            int count = contract ? entries.Length : definition.Class!.SlotCount;
            var methods = entries.ToDictionary(m => m.Method);
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (!Compiler.HasVirtualSlot(method) || !Compiler.VisibleToDerivedModule(method) && method.DeclaringSyntaxReferences.IsEmpty)
                    continue;
                if (!methods.Remove(Compiler.MethodKey(method), out var entry) ||
                    (uint)entry.Slot >= count || entry.Signature != FunctionEmitter.Signature(method, names: false) ||
                    contract && (entries[entry.Slot] != entry || entry.Function != null))
                    throw new CompileException($"Virtual method mismatch for '{method}'.");
                virtuals.Add(method, entry);
            }
            if (contract && methods.Count != 0)
                throw new CompileException($"Unexpected interface members for '{type}'.");
        }
        foreach (var type in compiler.Types) Define(type);
        data.Write(compiler.Layouts.InitialData);
    }

    string ExportFunction(string id)
    {
        if (!functionExports.TryGetValue(id, out var name))
            functionExports.Add(id, name = "link_" + functionExports.Count);
        return name;
    }

    // The loader needs base classes and implemented interfaces before each implementing class.
    TypeDefinition Define(INamedTypeSymbol type)
    {
        if (definitions.TryGetValue(type, out var known)) return known;
        ClassInfo? info = null;
        VirtualMethod[]? interfaceMethods = null;
        if (type.IsReferenceType && !type.IsStatic && type.TypeKind != TypeKind.Delegate)
        {
            TypeReference? parent = null;
            int count = 0;
            if (Compiler.BaseClass(type) is { } baseType)
            {
                var definition = Define(baseType);
                parent = new(Compiler.Owner(baseType), definition.Id);
                count = definition.Class!.SlotCount;
            }
            var methods = new List<VirtualMethod>();
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (!Compiler.HasVirtualSlot(method)) continue;
                int slot = method.OverriddenMethod is { } overridden
                    ? VirtualEntry(overridden, Compiler.Site(method)).Slot : count++;
                var entry = new VirtualMethod(Compiler.MethodKey(method), slot,
                    FunctionEmitter.Signature(method, names: false),
                    method.IsAbstract ? null : ExportImplementation(method, Compiler.Site(method)));
                virtuals.Add(method, entry);
                methods.Add(entry);
            }
            if (type.TypeKind == TypeKind.Interface)
                interfaceMethods = methods.ToArray();
            else
                info = new(parent, type.IsAbstract, count, methods.ToArray(), InterfaceMaps(type));
        }
        GenericInstance? generic = null;
        if (type.IsGenericType || Compiler.FrameworkDelegate(type))
        {
            // A delegate signature is available even when the library only ships metadata.
            var definition = type.DelegateInvokeMethod is { } invoke
                ? Compiler.TypeKey(invoke.ReturnType) + string.Concat(invoke.Parameters.Select(p => $"|{p.RefKind}:{Compiler.TypeKey(p.Type)}"))
                : Compiler.Site(type).ToString();
            string digest = ScriptReference.Digest(Encoding.UTF8.GetBytes(definition));
            generic = new(Compiler.TypeKey(type), digest, library && Compiler.IsScriptSymbol(type) && Compiler.VisibleToDerivedModule(type),
                Compiler.Layouts.GenericStatics.GetValueOrDefault(type));
        }
        var result = new TypeDefinition(types.Count + 1,
            type.ToDisplayString(Layouts.FullName), TypeDefinition.MetadataNameOf(type),
            type.IsStatic ? "static" : type.TypeKind.ToString().ToLowerInvariant(),
            type.EnumUnderlyingType?.ToDisplayString(Layouts.FullName), Compiler.Layouts.Types[type], info, interfaceMethods, generic);
        definitions.Add(type, result);
        types.Add(result);
        return result;
    }

    InterfaceMap[] InterfaceMaps(INamedTypeSymbol type)
    {
        if (type.Interfaces.IsEmpty) return [];
        var site = Compiler.Site(type);
        var maps = new List<InterfaceMap>();
        // Relisting a contract can replace its inherited map. Hiding a method alone cannot.
        var contracts = type.Interfaces.SelectMany(i => i.AllInterfaces.Prepend(i))
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var contract in contracts)
        {
            var definition = Define(contract);
            var targets = new InterfaceTarget?[definition.InterfaceMethods!.Length];
            foreach (var member in contract.GetMembers().OfType<IMethodSymbol>())
            {
                if (member.IsStatic) continue;
                if (type.FindImplementationForInterfaceMember(member) is not IMethodSymbol implementation)
                    throw Compiler.Error(site, $"Missing implementation for '{member}'.");
                // An inherited explicit implementation is private. Reuse its binding in the base map.
                if (!implementation.ExplicitInterfaceImplementations.IsEmpty &&
                    !SymbolEqualityComparer.Default.Equals(implementation.ContainingType, type))
                    continue;
                // A virtual implementation follows overrides, including those in future modules.
                targets[VirtualEntry(member, site).Slot] = Compiler.HasVirtualSlot(implementation)
                    ? new(VirtualEntry(implementation, site).Slot, null)
                    : new(null, ExportImplementation(implementation, site));
            }
            maps.Add(new(new(Compiler.Owner(contract), definition.Id), targets));
        }
        return maps.ToArray();
    }

    VirtualMethod VirtualEntry(IMethodSymbol method, SyntaxNode site)
    {
        if (!virtuals.TryGetValue(method, out var entry))
            throw Compiler.Error(site, $"Unsupported virtual method '{method}'.");
        return entry;
    }

    public string Call(IMethodSymbol method, SyntaxNode site, string arguments, string? virtualReceiver = null)
    {
        if (virtualReceiver == null || !Compiler.HasVirtualSlot(method))
            return $"(call {MethodName(method, site)} {arguments})";

        var entry = VirtualEntry(method, site);
        return Indirect(entry.Signature, arguments, VirtualIndex(method, entry.Slot, virtualReceiver));
    }

    string VirtualIndex(IMethodSymbol method, int slot, string virtualReceiver)
    {
        var start = method.ContainingType.TypeKind == TypeKind.Interface
            ? $"(call {Runtime("ss_interface")} {virtualReceiver} {TypeId(method.ContainingType)})"
            : $"(call {Runtime("ss_vtable")} {virtualReceiver})";
        return slot == 0 ? start : $"(i32.add {start} (i32.const {slot}))";
    }

    public string Indirect(string signature, string arguments, string index)
    {
        if (!signatures.TryGetValue(signature, out var id))
            signatures.Add(signature, id = "$sig" + signatures.Count);
        return $"(call_indirect (type {id}) {arguments} {index})";
    }

    public string StaticBase(INamedTypeSymbol type) =>
        Global(Compiler.Owner(type), type.IsGenericType ? $"generic_static_{definitions[type].Id}" : "static_base");

    public string TypeId(INamedTypeSymbol type) => Global(Compiler.Owner(type), $"type_{definitions[type].Id}");

    static string Escape(string text) => string.Concat(Encoding.UTF8.GetBytes(text).Select(b => $"\\{b:x2}"));

    string Global(string owner, string name)
    {
        var source = owner == Compiler.Compilation.AssemblyName ? "env" : "synmer:" + owner;
        if (!globals.TryGetValue((source, name), out var id))
            globals.Add((source, name), id = "$g" + globals.Count);
        return $"(global.get {id})";
    }

    public string MethodName(IMethodSymbol target, SyntaxNode site)
    {
        if (target.MethodKind == MethodKind.DelegateInvoke) return DelegateInvoker(target);
        if (Compiler.Methods.TryGetValue(target, out var local)) return local.Id;
        if (imports.TryGetValue(target, out var import)) return import.Id;
        var reference = Compiler.ImportedMethods.GetValueOrDefault(target) ??
            Compiler.ImportedInstances.GetValueOrDefault(target.ContainingType).Owner ??
            Compiler.References.GetValueOrDefault(target.ContainingAssembly);
        if (reference == null) throw Compiler.Error(site, $"Unsupported method '{target}'.");
        if (!reference.Interface.Links.TryGetValue(Compiler.MethodKey(target), out var name))
            throw Compiler.Error(site, $"Missing script export '{target}'. Build '{reference.Identity.Module}' with --library.");
        var id = "$import" + imports.Count;
        imports.Add(target, ("synmer:" + reference.Identity.Module, name, id));
        return id;
    }

    public string Runtime(string name)
    {
        runtime.Add(name);
        return "$" + name;
    }

    static (string Source, string Signature) RuntimeImport(string name) => name switch
    {
        "ss_alloc" or "ss_vtable" => ("synmer", "(param i32) (result i32)"),
        "ss_is" or "ss_interface" or "ss_delegate_combine" or "ss_delegate_remove" or "ss_delegate_equal" =>
            ("synmer", "(param i32 i32) (result i32)"),
        "ss_push" => ("synmer", "(param i32 i32 i32) (result i32)"),
        "ss_pop" => ("synmer", "(param i32)"),
        "ss_root_get" => ("synmer", "(param i64) (result i32)"),
        "ss_root_set" => ("synmer", "(param i64 i32)"),
        _ => throw new ArgumentException($"Unknown script runtime import '{name}'.")
    };

    public string FrameMap(List<int> offsets)
    {
        if (offsets.Count == 0) return "(i32.const 0)";

        // The runtime reads tables as aligned uint32_t arrays, even after byte-sized statics.
        long start = (data.Position + 3) & ~3L;
        data.Position = start;
        Span<byte> word = stackalloc byte[4];
        foreach (int offset in offsets)
        {
            BinaryPrimitives.WriteInt32LittleEndian(word, offset);
            data.Write(word);
        }
        return $"(i32.add {Global(Compiler.Compilation.AssemblyName!, "static_base")} (i32.const {start}))";
    }

    public string Emit(List<string> exports)
    {
        var functions = new StringBuilder();
        foreach (var (method, function) in Compiler.Methods)
        {
            if (method.IsAbstract) continue;
            functions.AppendLine(new FunctionEmitter(this, method, function).Emit());
            if (library && Compiler.Linkable(method))
                links.Add(Compiler.MethodKey(method), ExportFunction(function.Id));
        }
        functions.Append(helpers);
        foreach (var (id, name) in functionExports)
            functions.AppendLine($"(export \"{name}\" (func {id}))");
        functions.AppendLine(BindEntries(exports));

        var module = new StringBuilder("(module\n(import \"env\" \"memory\" (memory 2))\n");
        if (signatures.Count != 0)
            module.AppendLine("(import \"env\" \"functions\" (table 0 funcref))");
        foreach (var (signature, id) in signatures)
            module.AppendLine($"(type {id} (func {signature}))");
        foreach (var (key, id) in globals)
            module.AppendLine($"(import \"{Escape(key.Source)}\" \"{key.Name}\" (global {id} i32))");
        foreach (var (method, import) in imports)
            module.AppendLine($"(import \"{Escape(import.Source)}\" \"{Escape(import.Name)}\" (func {import.Id} {FunctionEmitter.Signature(method)}))");
        foreach (var (name, method) in mathImports)
        {
            string signature = name switch
            {
                "sincosf" => "(param f32) (result i64)",
                "round_digits_mode" => "(param f32 i32 i32) (result f32)",
                _ => FunctionEmitter.Signature(method, names: false)
            };
            module.AppendLine($"(import \"math\" \"{name}\" (func $math_{name} {signature}))");
        }
        foreach (string name in runtime)
        {
            var (source, signature) = RuntimeImport(name);
            module.AppendLine($"(import \"{source}\" \"{name}\" (func ${name} {signature}))");
        }
        return module.Append(functions).AppendLine(")").ToString();
    }

    public byte[] Manifest(byte[] assembly, byte[]? sources)
    {
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            abi = types.Any(t => t.Kind == "delegate") || callbacks.Count > 0 ||
                Compiler.References.Values.Any(r => r.Interface.Abi == 5) ? 5 :
                Compiler.HasGenerics || sources != null ? 4 :
                types.Any(t => t.InterfaceMethods != null) || Compiler.References.Values.Any(r => r.Interface.Abi == 3) ? 3 : 2,
            module = Compiler.Compilation.AssemblyName,
            referenceSha256 = ScriptReference.Digest(assembly),
            sourceSha256 = sources == null ? null : ScriptReference.Digest(sources),
            dependencies = Compiler.References.Values.Select(r => r.Identity),
            types,
            statics = Compiler.Layouts.Statics,
            data = data.ToArray(),
            links, entries, callbacks, dispatchKeys
        }, ScriptReference.Json);
    }
}
