using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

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

    public ITypeSymbol Type(ITypeSymbol type) => Substitute(type, this);
    public static ITypeSymbol RuntimeType(ITypeSymbol type) => Substitute(type, null);

    // Erase tuple labels recursively so layout and specialization share one identity.
    static ITypeSymbol Substitute(ITypeSymbol type, Substitution? binding)
    {
        if (type is ITypeParameterSymbol parameter && binding != null && binding.arguments.TryGetValue(parameter, out var argument))
            return argument;
        if (type is not INamedTypeSymbol { Arity: > 0 } named) return type;
        named = named.TupleUnderlyingType ?? named;
        ITypeSymbol[]? args = null;
        for (int i = 0; i < named.Arity; ++i)
        {
            var original = named.TypeArguments[i];
            var arg = Substitute(original, binding);
            if (!ReferenceEquals(arg, original)) (args ??= named.TypeArguments.ToArray())[i] = arg;
        }
        return args == null ? named : named.OriginalDefinition.Construct(args);
    }

    public T Member<T>(T member) where T : class, ISymbol
    {
        if (member.ContainingType is not { IsGenericType: true } open) return member;
        var type = (INamedTypeSymbol)Type(open);
        if (ReferenceEquals(type, open)) return member;
        return type.GetMembers(member.Name).OfType<T>().Single(m =>
            SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, member.OriginalDefinition));
    }

    public IMethodSymbol Method(IMethodSymbol method, ITypeSymbol? constrainedTo = null)
    {
        if (arguments.Count == 0 && !method.IsGenericMethod) return Member(method);
        var definition = Member(method.ConstructedFrom);
        // Close the interface before looking up its implementation. The constraint
        // identifies the dispatch type even when it isn't a parameter of the member.
        if (constrainedTo != null && method.IsStatic)
        {
            var owner = Type(constrainedTo);
            if (owner.FindImplementationForInterfaceMember(definition) is not IMethodSymbol implementation)
                throw new CompileException($"Missing static implementation of '{definition}' on '{owner}'.");
            definition = implementation;
        }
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
        // Roslyn omits the result type from the ID of an explicit conversion implementation.
        if (method.OriginalDefinition.ExplicitInterfaceImplementations is [{ MethodKind: MethodKind.Conversion } conversion])
            id += "~" + conversion.OriginalDefinition.GetDocumentationCommentId();
        if (!method.IsGenericMethod && !method.ContainingType.IsGenericType) return id;
        return $"{TypeKey(method.ContainingType)}::{id}<{string.Join(",", method.TypeArguments.Select(TypeKey))}>";
    }

    public string Owner(INamedTypeSymbol type) => type.IsGenericType || FrameworkDelegate(type)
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
        var initializersByType = new Dictionary<INamedTypeSymbol, FieldInitializers>(SymbolEqualityComparer.Default);
        var work = new Queue<(ISymbol Symbol, int Depth)>();
        foreach (var type in Types) work.Enqueue((type, 0));
        int depth = 0;
        int specializations = 0;
        Action<ITypeSymbol?> useType = Use;
        Action<IMethodSymbol> useMethod = Call;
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
                UseContract(type);
                if (type.TypeKind == TypeKind.Delegate) continue;
                foreach (var member in type.GetMembers())
                {
                    if (member is IFieldSymbol or IEventSymbol)
                    {
                        Use(StorageType(member));
                        if (HasGenerics && member.IsStatic && FieldInitializer(member) is { } init)
                            Scan(init, new Substitution(type));
                    }
                    if (member is not IMethodSymbol m || m.IsGenericMethod || type.TypeKind == TypeKind.Enum ||
                        m.IsImplicitlyDeclared && (m.MethodKind == MethodKind.StaticConstructor ||
                            type.IsValueType && m.MethodKind == MethodKind.Constructor))
                        continue;
                    // A non-generic base in another module can inherit a closed generic slot.
                    Use(m.OverriddenMethod?.ContainingType);
                    AddMethod(m);
                }
            }
            else
            {
                var method = (IMethodSymbol)item.Symbol;
                UseSignature(method);
                if (method.IsAbstract) continue;
                var function = Methods[method];
                var binding = function.Binding;
                if (method.MethodKind == MethodKind.Constructor)
                {
                    var owner = method.ContainingType;
                    if (!SymbolEqualityComparer.Default.Equals(function.Constructor?.ContainingType, owner))
                    {
                        if (!initializersByType.TryGetValue(owner, out var initializers))
                        {
                            initializers = InstanceInitializers(owner);
                            initializersByType.Add(owner, initializers);
                            foreach (var (_, init) in initializers.Fields) Scan(init.Value, binding, initializers);
                        }
                        function.FieldInitializers = initializers;
                    }
                    if (function.Constructor != null) Call(function.Constructor);
                    if (function.Initializer != null)
                        foreach (var argument in function.Initializer.Arguments) Scan(argument, binding, function);
                }
                if (function.Body != null) Scan(function.Body, binding, function);
            }
        }

        void AddMethod(IMethodSymbol method)
        {
            if (Methods.ContainsKey(method)) return;
            Methods.Add(method, BindMethod(method));
            work.Enqueue((method, depth));
        }

        void Argument(ITypeSymbol argument)
        {
            if (Scalar(argument) != SpecialType.None) return;
            if (argument is INamedTypeSymbol { IsTupleType: true, TupleElements.Length: >= 2 } tuple)
            {
                foreach (var element in tuple.TupleElements) Argument(element.Type);
                return;
            }
            if (argument is not INamedTypeSymbol named || named.IsStatic || !IsScriptSymbol(named) && !FrameworkDelegate(named))
                throw new CompileException($"Unsupported generic argument '{argument}'.");
            Use(argument);
        }

        // Local and imported types need the same dependencies. Invoke is generated
        // in the consumer, even when only an implicit delegate conversion uses it.
        void UseContract(INamedTypeSymbol type)
        {
            if (type.DelegateInvokeMethod is { } invoke)
            {
                UseSignature(invoke);
                return;
            }
            // Only reference types need runtime identity for their interfaces.
            if (type.IsValueType) return;
            Use(BaseClass(type));
            foreach (var contract in type.AllInterfaces) Use(contract);
        }

        void Use(ITypeSymbol? symbol)
        {
            if (symbol is not INamedTypeSymbol named || !named.IsGenericType && named.TypeKind != TypeKind.Delegate) return;
            var type = (INamedTypeSymbol)Substitution.RuntimeType(named);
            if (!seen.Add(type)) return;
            if (type.IsTupleType)
            {
                foreach (var element in type.TupleElements) Use(element.Type);
                return;
            }
            if (FrameworkDelegate(type))
            {
                foreach (var argument in type.TypeArguments) Argument(argument);
                Types.Add(type);
                return;
            }
            if (!type.IsGenericType)
            {
                // Local non-generic declarations are already in the initial queue.
                if (References.ContainsKey(type.ContainingAssembly)) UseContract(type);
                return;
            }
            if (IsView(type)) { Use(type.TypeArguments[0]); return; }
            if (!IsScriptSymbol(type)) return;
            foreach (var argument in type.TypeArguments) Argument(argument);
            if (exports.TryGetValue(TypeKey(type), out var import))
            {
                ImportedInstances.Add(type, import);
                UseContract(type);
                return;
            }
            if (type.DeclaringSyntaxReferences.IsEmpty && type.TypeKind != TypeKind.Delegate)
                throw new CompileException($"Missing generic source or exported instance for '{type}'.");
            Types.Add(type);
            work.Enqueue((type, depth));
        }

        void UseSignature(IMethodSymbol method)
        {
            Use(method.ReturnType);
            foreach (var p in method.Parameters) Use(p.Type);
        }

        void Call(IMethodSymbol method)
        {
            Use(method.ContainingType);
            if (method.MethodKind == MethodKind.DelegateInvoke) return;
            if (!method.IsGenericMethod)
            {
                // Local types enqueue all their non-generic methods. An imported
                // signature can mention types hidden between two conversions.
                if (!References.TryGetValue(method.ContainingAssembly, out var source) ||
                    method.ContainingType.IsGenericType && !ImportedInstances.ContainsKey(method.ContainingType))
                    return;
                // A published body can call a private helper with no public link.
                // Reuse the original field offsets and lower the helper in the consumer.
                if (!Linkable(method) && !method.IsAbstract && source.Sources != null)
                    AddMethod(method);
                else UseSignature(method);
                return;
            }
            foreach (var argument in method.TypeArguments) Argument(argument);
            if (functions.TryGetValue(MethodKey(method), out var provider))
            {
                if (ImportedMethods.TryAdd(method, provider)) UseSignature(method);
            }
            else if (method.DeclaringSyntaxReferences.IsEmpty)
                throw new CompileException($"Missing generic source or exported instance for '{method}'.");
            else AddMethod(method);
        }

        void Scan(IOperation body, Substitution binding, ScriptScope? scope = null) =>
            Analyze(body, binding, scope, useType, useMethod);
    }
}
