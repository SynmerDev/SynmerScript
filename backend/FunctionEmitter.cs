using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

namespace SynmerScript;

internal sealed partial class FunctionEmitter
{
    readonly WasmModule module;
    readonly Compiler compiler;
    readonly IMethodSymbol method;
    readonly ScriptMethod function;
    ScriptScope scope;
    Substitution binding => function.Binding;
    ITypeSymbol Closed(ITypeSymbol type) => binding.Type(type);
    readonly Dictionary<ISymbol, Slot> variables = new(SymbolEqualityComparer.Default);
    readonly List<string> locals = [];
    readonly List<int> roots = [];
    readonly List<int> temporaryRoots = [];
    int frameSize;
    string? initializerReceiver;

    public FunctionEmitter(WasmModule module, IMethodSymbol method, ScriptMethod function)
    {
        this.module = module;
        this.compiler = module.Compiler;
        this.method = method;
        this.function = function;
        scope = function;
    }

    static Exception Error(SyntaxNode site, string message) => Compiler.Error(site, message);
    static SpecialType Scalar(ITypeSymbol type) => Compiler.Scalar(type);
    public static string Wasm(SpecialType type) => type switch
    {
        System_Int64 or System_UInt64 => "i64",
        System_Single => "f32",
        System_Double => "f64",
        _ => "i32"
    };

    static string Representation(ITypeSymbol type) => Wasm(Scalar(type));
    internal static bool Aggregate(ITypeSymbol type) => type.IsValueType && type.SpecialType != System_Void && Scalar(type) == None;
    static string Get(string name) => $"(local.get {name})";
    static string I32(int n) => $"(i32.const {n})";
    static string Add(string address, int offset) =>
        offset == 0 ? address : $"(i32.add {address} {I32(offset)})";
    static string Block(string wasm, string instructions) => $"(block (result {wasm}) {instructions})";

    string Temp(string wasmType)
    {
        string id = "$t" + locals.Count;
        locals.Add($"(local {id} {wasmType})");
        return id;
    }

    public static string Signature(IMethodSymbol method, bool names = true)
    {
        var signature = new StringBuilder();
        void Param(string name, string type) =>
            signature.Append(names ? $"(param {name} {type}) " : $"(param {type})");
        if (!method.IsStatic) Param("$this", "i32");
        if (Aggregate(method.ReturnType)) Param("$dest", "i32");
        foreach (var p in method.Parameters)
        {
            string wasm = p.RefKind != RefKind.None ? "i32" : Representation(p.Type);
            Param($"$p{p.Ordinal}", wasm);
        }
        if (!method.ReturnsVoid && !Aggregate(method.ReturnType))
            signature.Append($"(result {Representation(method.ReturnType)})");
        return signature.ToString();
    }

    public string Emit()
    {
        if (function.Body == null && method.AssociatedSymbol is IPropertySymbol property)
        {
            var slot = BackingField(property, property.Type);
            var access = method.MethodKind == MethodKind.PropertySet ? Store(slot, Get("$p0"))
                : Aggregate(slot.Type) ? Store(new(slot.Type, Get("$dest")), slot.Place) : Read(slot);
            return $"(func {function.Id} {Signature(method)} {access})";
        }
        if (function.Body == null && method.AssociatedSymbol is IEventSymbol ev)
        {
            var slot = BackingField(ev, ev.Type);
            var kind = method.MethodKind == MethodKind.EventAdd ? BinaryOperatorKind.Add : BinaryOperatorKind.Subtract;
            var access = Store(slot, DelegateOperation(kind, Read(slot), Get("$p0")));
            return $"(func {function.Id} {Signature(method)} {access})";
        }

        var code = new StringBuilder();
        bool aggregateResult = Aggregate(method.ReturnType);
        if (!method.ReturnsVoid && !aggregateResult)
        {
            string wasm = Representation(method.ReturnType);
            locals.Add($"(local $result {wasm})");
        }

        if (method.MethodKind == MethodKind.DelegateInvoke && function.Lambda == null)
            code.AppendLine(InvokeList());
        else
        {
            BindVariables(code);
            if (function.FieldInitializers is { } initializers) DeclareLocals(initializers.Locals);
            DeclareLocals(function.Locals);
            if (method.MethodKind == MethodKind.Constructor) EmitConstructor(code);
            if (function.Body != null) code.AppendLine(Statement(function.Body));
            if (!method.ReturnsVoid) code.AppendLine("(unreachable)");
        }

        string push = "", pop = "";
        if (frameSize > 0)
        {
            locals.Add("(local $frame i32)");
            push = $"(local.set $frame (call {module.Runtime("ss_push")} {I32(frameSize)} {I32(roots.Count)} {module.FrameMap(roots)}))";
            pop = $"(call {module.Runtime("ss_pop")} (local.get $frame))";
        }
        string result = aggregateResult || method.ReturnsVoid ? "" : Get("$result");
        return $"(func {function.Id} {Signature(method)}\n{string.Join(' ', locals)}\n{push}\n(block $exit\n{code})\n{pop} {result})";
    }

    Slot BackingField(ISymbol member, ITypeSymbol type)
    {
        var address = member.IsStatic ? module.StaticBase(member.ContainingType) : Get("$this");
        return new(type, Add(address, compiler.Layouts.Offsets[member]));
    }

    void EmitConstructor(StringBuilder code)
    {
        var target = function.Constructor;
        if (function.FieldInitializers is { } initializers)
        {
            scope = initializers;
            foreach (var (field, init) in initializers.Fields)
            {
                var location = new Slot(Compiler.StorageType(field), Add(Get("$this"), compiler.Layouts.OffsetOf(field)));
                code.Append(EnterLocals(init.Locals));
                code.AppendLine(Finish(Store(location, Value(init.Value))));
                code.Append(ClearLocals(init.Locals));
            }
            scope = function;
        }
        if (target == null) return;

        var initializer = function.Initializer;
        if (initializer?.Parent?.Parent is IConstructorBodyOperation constructor)
            code.Append(EnterLocals(constructor.Locals));
        var args = initializer != null ? Arguments(initializer.Arguments, code) : target.Parameters.Select(p =>
        {
            var value = p.ExplicitDefaultValue == null ? Default(p.Type) : Constant(Scalar(p.Type), p.ExplicitDefaultValue);
            return p.RefKind is RefKind.In or RefKind.RefReadOnlyParameter ? TemporaryAddress(p.Type, value) : value;
        });
        var site = initializer?.Syntax ?? Compiler.Site(method);
        code.AppendLine(Finish(module.Call(target, site, $"{Get("$this")} {string.Join(' ', args)}")));
    }

    string Return(IOperation? value)
    {
        if (value == null) return "(br $exit)";
        var save = Aggregate(method.ReturnType)
            ? Value(value, new(method.ReturnType, Get("$dest")))
            : $"(local.set $result {Value(value)})";
        temporaryRoots.Clear();
        return $"{save} (br $exit)";
    }

    string Finish(string statement) => statement + DetachCleanup();

    string Condition(string value)
    {
        if (temporaryRoots.Count == 0) return value;
        var temp = Temp("i32");
        return Block("i32", $"(local.set {temp} {value}) {DetachCleanup()} {Get(temp)}");
    }

    string DetachCleanup()
    {
        var cleanup = new StringBuilder();
        foreach (int offset in temporaryRoots)
            cleanup.Append($" (i32.store offset={offset} (local.get $frame) (i32.const 0))");
        temporaryRoots.Clear();
        return cleanup.ToString();
    }
}
