using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

namespace SynmerScript;

internal sealed partial class FunctionEmitter
{
    readonly WasmModule module;
    readonly Compiler compiler;
    readonly IMethodSymbol method;
    readonly Substitution binding;
    ITypeSymbol Closed(ITypeSymbol type) => binding.Type(type);
    readonly Dictionary<ISymbol, Slot> variables = new(SymbolEqualityComparer.Default);
    readonly HashSet<ISymbol> addressTaken = new(SymbolEqualityComparer.Default);
    readonly List<string> locals = [];
    readonly List<int> roots = [];
    readonly List<int> temporaryRoots = [];
    int frameSize;
    string? initializerReceiver;

    public FunctionEmitter(WasmModule module, IMethodSymbol method)
    {
        this.module = module;
        this.compiler = module.Compiler;
        this.method = method;
        binding = new(method.ContainingType, method);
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
    static bool Aggregate(ITypeSymbol type) => type.IsValueType && type.SpecialType != System_Void && Scalar(type) == None;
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
        IBlockOperation? body = null;
        IInvocationOperation? initializer = null;
        if (!method.IsImplicitlyDeclared)
        {
            var syntax = Compiler.Site(method);
            var operation = compiler.Model(syntax).GetOperation(syntax);
            if (operation is IConstructorBodyOperation
                { Initializer: IExpressionStatementOperation { Operation: IInvocationOperation call } })
                initializer = call;
            body = operation switch
            {
                IMethodBodyBaseOperation definition => definition.BlockBody ?? definition.ExpressionBody!,
                IBlockOperation expression => expression,
                _ => throw Error(syntax, "Expected a method or accessor body.")
            };
            foreach (var argument in operation.Descendants().OfType<IArgumentOperation>())
            {
                if (argument.Parameter?.RefKind == RefKind.None) continue;
                var value = argument.Value is IDeclarationExpressionOperation decl ? decl.Expression : argument.Value;
                if (value is ILocalReferenceOperation local) addressTaken.Add(local.Local);
                if (value is IParameterReferenceOperation param) addressTaken.Add(param.Parameter);
            }
        }

        var code = new StringBuilder();
        bool aggregateResult = Aggregate(method.ReturnType);
        foreach (var p in method.Parameters)
        {
            var parameter = method.OriginalDefinition.Parameters[p.Ordinal];
            var name = "$p" + p.Ordinal;
            bool address = p.RefKind != RefKind.None || Aggregate(p.Type);
            if (address) variables.Add(parameter, new(p.Type, Get(name)));
            else if (p.Type.IsReferenceType || addressTaken.Contains(parameter))
            {
                var slot = Allocate(p.Type, temporary: false);
                variables.Add(parameter, slot);
                code.AppendLine(Store(slot, Get(name)));
            }
            else variables.Add(parameter, new(p.Type, name, Local: true));
        }
        if (!method.ReturnsVoid && !aggregateResult)
        {
            string wasm = Representation(method.ReturnType);
            locals.Add($"(local $result {wasm})");
        }

        if (method.MethodKind == MethodKind.Constructor)
            EmitConstructor(code, initializer);
        if (body != null) code.AppendLine(Statement(body));
        if (!method.ReturnsVoid) code.AppendLine("(unreachable)");

        string push = "", pop = "";
        if (frameSize > 0)
        {
            locals.Add("(local $frame i32)");
            push = $"(local.set $frame (call {module.Runtime("ss_push")} {I32(frameSize)} {I32(roots.Count)} {module.FrameMap(roots)}))";
            pop = $"(call {module.Runtime("ss_pop")} (local.get $frame))";
        }
        string result = aggregateResult || method.ReturnsVoid ? "" : Get("$result");
        return $"(func {compiler.Methods[method]} {Signature(method)}\n{string.Join(' ', locals)}\n{push}\n(block $exit\n{code})\n{pop} {result})";
    }

    void EmitConstructor(StringBuilder code, IInvocationOperation? initializer)
    {
        var type = method.ContainingType;
        // A call to the implicit struct constructor only zeroes storage, already done by Create.
        if (type.IsValueType && initializer?.TargetMethod.IsImplicitlyDeclared == true) initializer = null;
        var target = initializer == null ? null : binding.Method(initializer.TargetMethod);
        if (!SymbolEqualityComparer.Default.Equals(target?.ContainingType, type))
            EmitInitializers(code);
        if (initializer != null)
        {
            if (target!.ContainingType.SpecialType == System_Object) return;
            var args = Arguments(initializer.Arguments, code);
            code.AppendLine(Finish(module.Call(target, initializer.Syntax, $"{Get("$this")} {string.Join(' ', args)}")));
        }
        else if (Compiler.BaseClass(type) is { } parent)
        {
            // A synthesized constructor has no syntax operation. Roslyn has already checked base().
            target = parent.InstanceConstructors
                .Where(c => c.Parameters.All(p => p.IsOptional) && compiler.Model(Compiler.Site(type)).Compilation.IsSymbolAccessibleWithin(c, type))
                .MinBy(c => c.Parameters.Length)!;
            var args = target.Parameters.Select(p =>
            {
                var value = p.ExplicitDefaultValue == null ? Default(p.Type) : Constant(Scalar(p.Type), p.ExplicitDefaultValue);
                return p.RefKind is RefKind.In or RefKind.RefReadOnlyParameter ? TemporaryAddress(p.Type, value) : value;
            });
            code.AppendLine(Finish(module.Call(target, Compiler.Site(type), $"{Get("$this")} {string.Join(' ', args)}")));
        }
    }

    void EmitInitializers(StringBuilder code)
    {
        var type = (TypeDeclarationSyntax)Compiler.Site(method.ContainingType);
        var model = compiler.Model(type);
        foreach (var declaration in type.Members.OfType<FieldDeclarationSyntax>())
        foreach (var variable in declaration.Declaration.Variables)
        {
            if (variable.Initializer is not { } initializer) continue;
            var field = binding.Member((IFieldSymbol)model.GetDeclaredSymbol(variable)!);
            if (field.IsStatic) continue;
            var value = ((IFieldInitializerOperation)model.GetOperation(initializer)!).Value;
            var location = new Slot(field.Type, Add(Get("$this"), compiler.Layouts.Offsets[field]));
            code.AppendLine(Finish(Store(location, Value(value))));
        }
    }

    string Return(IOperation? value)
    {
        if (value == null) return "(br $exit)";
        var result = Value(value);
        var save = Aggregate(method.ReturnType)
            ? Store(new(method.ReturnType, Get("$dest")), result)
            : $"(local.set $result {result})";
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
