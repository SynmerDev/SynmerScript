using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SynmerScript;

// Roslyn operations belong to the open definition. Keep its overload and member bindings
// when lowering a closed body, including calls whose type arguments were inferred.
internal sealed class Substitution
{
    readonly Dictionary<ITypeParameterSymbol, ITypeSymbol> arguments = new(SymbolEqualityComparer.Default);

    public Substitution(INamedTypeSymbol owner, IMethodSymbol? method = null)
    {
        for (int i = 0; i < owner.Arity; i++)
            arguments.Add(owner.OriginalDefinition.TypeParameters[i], owner.TypeArguments[i]);
        if (method != null)
            for (int i = 0; i < method.Arity; i++)
                arguments.Add(method.OriginalDefinition.TypeParameters[i], method.TypeArguments[i]);
    }

    public ITypeSymbol Type(ITypeSymbol type)
    {
        if (arguments.Count == 0) return type;
        if (type is ITypeParameterSymbol parameter && arguments.TryGetValue(parameter, out var argument))
            return argument;
        if (type is not INamedTypeSymbol { Arity: > 0 } named) return type;
        return named.OriginalDefinition.Construct(named.TypeArguments.Select(Type).ToArray());
    }

    public T Member<T>(T member) where T : class, ISymbol
    {
        if (arguments.Count == 0 || member.ContainingType is not { IsGenericType: true } open) return member;
        var type = (INamedTypeSymbol)Type(open);
        return type.GetMembers(member.Name).OfType<T>().Single(m =>
            SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, member.OriginalDefinition));
    }

    public IMethodSymbol Method(IMethodSymbol method)
    {
        if (arguments.Count == 0) return method;
        var definition = Member(method.ConstructedFrom);
        return method.IsGenericMethod ? definition.Construct(method.TypeArguments.Select(Type).ToArray()) : definition;
    }
}

partial class Compiler
{
    public bool HasGenerics { get; private set; }
    public Dictionary<INamedTypeSymbol, (ScriptReference Owner, TypeDefinition Definition)> ImportedInstances { get; }
        = new(SymbolEqualityComparer.Default);
    public Dictionary<IMethodSymbol, ScriptReference> ImportedMethods { get; } = new(SymbolEqualityComparer.Default);

    public byte[] SourcePackage() =>
        JsonSerializer.SerializeToUtf8Bytes(Compilation.SyntaxTrees.Select(tree => tree.GetText().ToString()));

    public bool IsScriptSymbol(ISymbol symbol) =>
        SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, Compilation.Assembly) ||
        References.ContainsKey(symbol.ContainingAssembly);

    // Assembly-qualified nominal identity. Nullable reference annotations are erased.
    public static string TypeKey(ITypeSymbol type)
    {
        var key = new StringBuilder();
        Append(type);
        return key.ToString();

        void Append(ITypeSymbol argument)
        {
            if (argument is not INamedTypeSymbol named || named.TypeKind == TypeKind.Error)
                throw new CompileException($"Unsupported generic argument '{argument}'.");
            if (key.Length > 65536)
                throw new CompileException("Generic type key exceeds 64 Ki characters. Check for expanding recursion.");
            var module = named.ContainingAssembly.Name;
            key.Append(module.Length).Append(':').Append(module).Append('/').Append(TypeDefinition.MetadataNameOf(named));
            for (int i = 0; i < named.Arity; i++)
            {
                key.Append(i == 0 ? '<' : ',');
                Append(named.TypeArguments[i]);
            }
            if (named.Arity > 0) key.Append('>');
        }
    }

    public static string MethodKey(IMethodSymbol method)
    {
        string id = method.OriginalDefinition.GetDocumentationCommentId()!;
        if (!method.IsGenericMethod && !method.ContainingType.IsGenericType) return id;
        return $"{TypeKey(method.ContainingType)}::{id}<{string.Join(",", method.TypeArguments.Select(TypeKey))}>";
    }

    public string Owner(INamedTypeSymbol type) => type.IsGenericType
        ? ImportedInstances.TryGetValue(type, out var import) ? import.Owner.Identity.Module : Compilation.AssemblyName!
        : type.ContainingAssembly.Name;

    ISymbol RequestedInstance(string text)
    {
        var tree = Compilation.SyntaxTrees.First();
        var model = models[tree];
        int end = tree.GetRoot().FullSpan.End;
        var expression = SyntaxFactory.ParseExpression(text);
        if (!expression.ContainsDiagnostics)
        {
            var info = model.GetSpeculativeSymbolInfo(end, expression, SpeculativeBindingOption.BindAsExpression);
            var symbol = info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
            if (symbol is (INamedTypeSymbol { IsGenericType: true, IsUnboundGenericType: false } or
                IMethodSymbol { IsGenericMethod: true }) && VisibleToDerivedModule(symbol) && IsScriptSymbol(symbol))
            {
                // Speculative lookup identifies the symbol but does not report constraint errors.
                // Bind the closed use in a separate tree, excluded from codegen and the reference image.
                static string Name(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                string probe;
                if (symbol is IMethodSymbol method)
                {
                    var owner = Name(method.ContainingType);
                    var receiver = method.IsStatic ? owner : $"default({owner})!";
                    probe = $"var f = {receiver}.@{method.Name}<{string.Join(",", method.TypeArguments.Select(Name))}>;";
                }
                else probe = $"_ = typeof({Name((INamedTypeSymbol)symbol)});";
                var check = CSharpSyntaxTree.ParseText($"file class Probe {{ void Check() {{ {probe} }} }}",
                    (CSharpParseOptions)tree.Options, "--instantiate");
                CheckDiagnostics(Compilation.AddSyntaxTrees(check).GetSemanticModel(check).GetDiagnostics());
                return symbol;
            }
        }
        throw new CompileException($"--instantiate '{text}' must identify one visible closed generic type or method.");
    }

    void Specialize(List<string> requests)
    {
        var exports = new Dictionary<string, (ScriptReference, TypeDefinition)>();
        var functions = new Dictionary<string, ScriptReference>();
        foreach (var reference in References.Values.OrderBy(r => r.Identity.Module, StringComparer.Ordinal))
        {
            if (reference.Interface.Abi < 4) continue;
            HasGenerics = true;
            foreach (var type in reference.Interface.Types)
                if (type.Generic is { Exported: true } instance)
                    exports.TryAdd(instance.Key, (reference, type));
            foreach (var key in reference.Interface.Links.Keys)
                if (!key.StartsWith("M:", StringComparison.Ordinal)) functions.TryAdd(key, reference);
        }

        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var work = new Queue<(ISymbol Symbol, int Depth)>();
        foreach (var type in Types) work.Enqueue((type, 0));
        int depth = 0;
        int specializations = 0;
        foreach (string request in requests)
        {
            var symbol = RequestedInstance(request);
            if (symbol is IMethodSymbol method) Call(method);
            else Use((INamedTypeSymbol)symbol);
        }
        while (work.TryDequeue(out var item))
        {
            depth = item.Depth + 1;
            if (item.Symbol is INamedTypeSymbol { IsGenericType: true } or IMethodSymbol { IsGenericMethod: true })
            {
                // Bound breadth too: one method may recursively request multiple larger instantiations.
                if (depth > 128 || ++specializations > 16384)
                    throw new CompileException("Generic instantiation limit exceeded. Check for expanding recursion.");
            }
            if (item.Symbol is INamedTypeSymbol type)
            {
                Use(BaseClass(type));
                foreach (var contract in type.AllInterfaces) Use(contract);
                var binding = new Substitution(type);
                foreach (var member in type.GetMembers())
                {
                    if (member is IFieldSymbol field)
                    {
                        Use(field.Type);
                        if (HasGenerics && !field.IsImplicitlyDeclared &&
                            Site(field) is VariableDeclaratorSyntax { Initializer: { } init })
                            Scan(init, binding);
                    }
                    if (member is not IMethodSymbol m || m.IsGenericMethod || type.TypeKind == TypeKind.Enum ||
                        m.IsImplicitlyDeclared && (m.MethodKind == MethodKind.StaticConstructor || type.IsValueType))
                        continue;
                    // A non-generic base in another module can inherit a closed generic slot.
                    Use(m.OverriddenMethod?.ContainingType);
                    AddMethod(m);
                }
            }
            else
            {
                var method = (IMethodSymbol)item.Symbol;
                Use(method.ReturnType);
                foreach (var p in method.Parameters) Use(p.Type);
                if (HasGenerics && !method.IsImplicitlyDeclared && !method.IsAbstract)
                    Scan(Site(method), new Substitution(method.ContainingType, method));
            }
        }

        void AddMethod(IMethodSymbol method)
        {
            if (Methods.TryAdd(method, "$f" + Methods.Count)) work.Enqueue((method, depth));
        }

        void Argument(ITypeSymbol argument)
        {
            if (Scalar(argument) != SpecialType.None) return;
            if (argument is not INamedTypeSymbol named || named.IsStatic || !IsScriptSymbol(named))
                throw new CompileException($"Unsupported generic argument '{argument}'.");
            Use(argument);
        }

        void Use(ITypeSymbol? symbol)
        {
            if (symbol is not INamedTypeSymbol { IsGenericType: true } type || !seen.Add(type)) return;
            if (IsView(type)) { Use(type.TypeArguments[0]); return; }
            if (!IsScriptSymbol(type)) return;
            foreach (var argument in type.TypeArguments) Argument(argument);
            if (exports.TryGetValue(TypeKey(type), out var import))
            {
                ImportedInstances.Add(type, import);
                Use(BaseClass(type));
                foreach (var contract in type.AllInterfaces) Use(contract);
                return;
            }
            if (type.DeclaringSyntaxReferences.IsEmpty)
                throw new CompileException($"Missing generic source or exported instance for '{type}'.");
            Types.Add(type);
            work.Enqueue((type, depth));
        }

        void Call(IMethodSymbol method)
        {
            Use(method.ContainingType);
            if (!method.IsGenericMethod)
            {
                // A published body can call a private helper with no public link.
                // Reuse the original field offsets and lower the helper in the consumer.
                if (!VisibleToDerivedModule(method) && !method.IsAbstract &&
                    References.TryGetValue(method.ContainingAssembly, out var source) && source.Sources != null &&
                    (!method.ContainingType.IsGenericType || ImportedInstances.ContainsKey(method.ContainingType)))
                    AddMethod(method);
                return;
            }
            foreach (var argument in method.TypeArguments) Argument(argument);
            if (functions.TryGetValue(MethodKey(method), out var provider))
                ImportedMethods.TryAdd(method, provider);
            else if (method.DeclaringSyntaxReferences.IsEmpty)
                throw new CompileException($"Missing generic source or exported instance for '{method}'.");
            else AddMethod(method);
        }

        void Scan(SyntaxNode node, Substitution binding)
        {
            var body = Model(node).GetOperation(node);
            if (body == null) return;
            foreach (var op in body.DescendantsAndSelf())
            {
                if (op.Type != null) Use(binding.Type(op.Type));
                switch (op)
                {
                    case IInvocationOperation call: Call(binding.Method(call.TargetMethod)); break;
                    case IObjectCreationOperation { Constructor: { } ctor }:
                        if (!ctor.IsImplicitlyDeclared) Call(binding.Method(ctor));
                        break;
                    case IPropertyReferenceOperation property:
                        Use(binding.Type(property.Property.ContainingType));
                        if (property.Property.GetMethod is { } getter) Call(binding.Method(getter));
                        if (property.Property.SetMethod is { } setter) Call(binding.Method(setter));
                        break;
                    case IMemberReferenceOperation member: Use(binding.Type(member.Member.ContainingType)); break;
                    case IVariableDeclaratorOperation variable: Use(binding.Type(variable.Symbol.Type)); break;
                    case IIsTypeOperation test: Use(binding.Type(test.TypeOperand)); break;
                    case ITypePatternOperation pattern: Use(binding.Type(pattern.MatchedType)); break;
                    case IDeclarationPatternOperation { MatchedType: { } match }: Use(binding.Type(match)); break;
                }
            }
        }
    }
}
