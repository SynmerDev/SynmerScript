using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Operations;

namespace SynmerScript;

internal sealed class CompileException(string message) : Exception(message);

internal sealed partial class Compiler
{
    public CSharpCompilation Compilation { get; }
    public List<INamedTypeSymbol> Types { get; } = [];
    public Dictionary<IMethodSymbol, ScriptMethod> Methods { get; } = new(SymbolEqualityComparer.Default);
    public Layouts Layouts { get; }
    public Dictionary<IAssemblySymbol, ScriptReference> References { get; } = new(SymbolEqualityComparer.Default);
    public INamedTypeSymbol? MathF { get; }
    public INamedTypeSymbol MidpointRounding { get; }

    readonly Dictionary<SyntaxTree, SemanticModel> models = [];
    readonly INamedTypeSymbol? span;
    readonly INamedTypeSymbol? readOnlySpan;

    public Compiler(string name, IEnumerable<string> files, IReadOnlyList<ScriptReference> references, List<string> instances)
    {
        var options = new CSharpParseOptions(LanguageVersion.CSharp12);
        var trees = files.Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), options, path));
        var core = MetadataReference.CreateFromFile(Path.Combine(AppContext.BaseDirectory, "refs", "System.Runtime.dll"));
        var memory = MetadataReference.CreateFromFile(Path.Combine(AppContext.BaseDirectory, "refs", "System.Memory.dll"));
        string[] nullability = ["CS8600", "CS8601", "CS8602", "CS8603", "CS8604", "CS8618", "CS8625"];
        var settings = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            nullableContextOptions: NullableContextOptions.Enable, deterministic: true,
            specificDiagnosticOptions: nullability.ToDictionary(id => id, _ => ReportDiagnostic.Error));
        var modules = new Dictionary<string, Dependency>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in references)
        {
            var id = reference.Identity;
            if (name.Equals(id.Module, StringComparison.OrdinalIgnoreCase) || !modules.TryAdd(id.Module, id))
                throw new CompileException($"Invalid or duplicate module '{id.Module}'.");
        }
        foreach (var dependency in references.SelectMany(r => r.Interface.Dependencies))
            if (modules.GetValueOrDefault(dependency.Module) != dependency)
                throw new CompileException($"Missing or mismatched --reference for '{dependency.Module}'.");

        // Bind published source in its original assembly, with exactly its declared dependencies.
        var byName = references.ToDictionary(r => r.Identity.Module);
        var images = new Dictionary<string, MetadataReference>();
        MetadataReference Image(ScriptReference reference)
        {
            string owner = reference.Identity.Module;
            if (images.TryGetValue(owner, out var known)) return known;
            MetadataReference image = reference.Assembly;
            if (reference.Sources != null)
            {
                var source = reference.Sources.Select((text, i) => CSharpSyntaxTree.ParseText(text, options, $"{owner}/{i}.cs"));
                var dependencies = reference.Interface.Dependencies.Select(d => Image(byName[d.Module]));
                var library = CSharpCompilation.Create(owner, source, [core, memory, .. dependencies], settings);
                CheckDiagnostics(library.GetDiagnostics());
                foreach (var tree in library.SyntaxTrees) models.Add(tree, library.GetSemanticModel(tree));
                image = library.ToMetadataReference();
            }
            images.Add(owner, image);
            return image;
        }
        Compilation = CSharpCompilation.Create(name, trees, [core, memory, .. references.Select(Image)], settings);
        CheckDiagnostics(Compilation.GetDiagnostics());
        foreach (var reference in references)
        {
            if (Compilation.GetAssemblyOrModuleSymbol(Image(reference)) is not IAssemblySymbol assembly ||
                assembly.Name != reference.Identity.Module)
                throw new CompileException($"Invalid or duplicate module '{reference.Identity.Module}'.");
            References.Add(assembly, reference);
        }
        var system = (IAssemblySymbol)Compilation.GetAssemblyOrModuleSymbol(core)!;
        MathF = system.GetTypeByMetadataName("System.MathF");
        MidpointRounding = system.GetTypeByMetadataName("System.MidpointRounding")!;
        span = system.GetTypeByMetadataName("System.Span`1");
        readOnlySpan = system.GetTypeByMetadataName("System.ReadOnlySpan`1");

        var constants = new List<IOperation>();
        foreach (var tree in Compilation.SyntaxTrees)
        {
            var model = Compilation.GetSemanticModel(tree);
            models.Add(tree, model);
            var root = tree.GetCompilationUnitRoot();
            if ((model.GetNullableContext(0) & NullableContext.Enabled) != NullableContext.Enabled)
                throw Error(root, "All script files must enable nullable analysis.");
            foreach (var trivia in root.DescendantTrivia())
                if (trivia.IsDirective && trivia.GetStructure() is NullableDirectiveTriviaSyntax or PragmaWarningDirectiveTriviaSyntax)
                    throw Error(trivia.GetStructure()!, "Scripts cannot override compiler diagnostics or nullability.");
            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                        var type = (MemberDeclarationSyntax)node;
                        if (type is not (ClassDeclarationSyntax or StructDeclarationSyntax or EnumDeclarationSyntax or InterfaceDeclarationSyntax or DelegateDeclarationSyntax)
                            || type is TypeDeclarationSyntax { ParameterList: not null }
                            || type.Modifiers.Any(SyntaxKind.PartialKeyword) || type.Modifiers.Any(SyntaxKind.FileKeyword))
                            throw Error(type, "Expected a single class, struct, enum, interface or delegate declaration.");
                        var symbol = (INamedTypeSymbol)model.GetDeclaredSymbol(type)!;
                        if (symbol.IsRefLikeType || symbol.ContainingType?.IsGenericType == true ||
                            symbol.TypeParameters.Any(p => p.Variance != VarianceKind.None))
                            throw Error(type, "Unsupported ref structs, types nested in generic types or variance.");
                        if (symbol.TypeKind == TypeKind.Interface)
                        {
                            foreach (var member in symbol.GetMembers())
                                if (member is not INamedTypeSymbol &&
                                    (!member.IsAbstract || member.DeclaredAccessibility != Accessibility.Public))
                                    throw Error(Site(member), "Interfaces support only public abstract instance or static members.");
                        }
                        if (symbol.IsValueType && !symbol.Interfaces.IsEmpty)
                            CheckStructInterfaces(symbol, type);
                        if (symbol.Arity != 0) HasGenerics = true;
                        else Types.Add(symbol);
                        break;
                    case MethodDeclarationSyntax { TypeParameterList: not null } declaration:
                        HasGenerics = true;
                        var generic = model.GetDeclaredSymbol(declaration)!;
                        if (HasVirtualSlot(generic) || !generic.IsStatic && !generic.ExplicitInterfaceImplementations.IsEmpty)
                            throw Error(declaration, "Generic virtual and instance interface methods are unsupported.");
                        CheckMethod(generic);
                        break;
                    case AttributeSyntax attr:
                        var attribute = model.GetSymbolInfo(attr).Symbol?.ContainingType;
                        if (attr.Parent?.Parent is not StructDeclarationSyntax ||
                            attribute?.SpecialType != SpecialType.System_Runtime_CompilerServices_InlineArrayAttribute)
                            throw Error(attr, "Only the InlineArray attribute on structs is supported.");
                        var inline = (IAttributeOperation)model.GetOperation(attr)!;
                        constants.Add(((IObjectCreationOperation)inline.Operation).Arguments[0].Value);
                        break;
                    case EqualsValueClauseSyntax value when
                        value.Parent is ParameterSyntax or EnumMemberDeclarationSyntax ||
                        value.Parent is PropertyDeclarationSyntax property && property.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                        value.Parent is VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax field } &&
                        (field.Modifiers.Any(SyntaxKind.StaticKeyword) || field.Modifiers.Any(SyntaxKind.ConstKeyword)):
                        constants.Add(((ISymbolInitializerOperation)model.GetOperation(value)!).Value);
                        break;
                    case MemberDeclarationSyntax member when member is not (BaseNamespaceDeclarationSyntax or
                        BaseFieldDeclarationSyntax or EventDeclarationSyntax or PropertyDeclarationSyntax or IndexerDeclarationSyntax or
                        EnumMemberDeclarationSyntax or MethodDeclarationSyntax or ConstructorDeclarationSyntax or
                        OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax):
                    case LocalFunctionStatementSyntax:
                        throw Error(node, $"Unsupported declaration or expression '{node.Kind()}'.");
                }
            }
        }
        Specialize(instances);
        Layouts = new Layouts(this);
        foreach (var value in constants) Constants.Check(this, value);
        foreach (var type in Types)
        {
            if (type.DelegateInvokeMethod is { } invoke)
            {
                CheckSignature(invoke, type.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax());
                continue;
            }
            if (!type.IsValueType)
                foreach (var contract in type.Interfaces)
                    if (!Layouts.Types.ContainsKey(contract))
                        throw Error(Site(type), $"Unsupported interface '{contract}'.");
            foreach (var member in type.GetMembers())
            {
                if (member is IFieldSymbol { IsVolatile: true })
                    throw Error(Site(member), "Volatile fields are unsupported.");
                if (member is IFieldSymbol { IsConst: true } constant)
                    RequireType(constant.Type, Site(constant));
            }
        }
        foreach (var method in Methods.Keys) CheckSignature(method, Site(method));

        void CheckSignature(IMethodSymbol method, SyntaxNode? site)
        {
            if (method.RefKind != RefKind.None)
                throw Error(site, "Delegate reference returns are unsupported.");
            if (method.OverriddenMethod is { } parent)
                CheckDelegateVariance(method.ReturnType, parent.ReturnType, site);
            if (!method.ReturnsVoid) RequireType(method.ReturnType, site);
            foreach (var p in method.Parameters)
            {
                var parameterSite = method.MethodKind == MethodKind.DelegateInvoke ? site : Site(p);
                RequireType(p.Type, parameterSite, allowView: p.RefKind == RefKind.None);
                if (p.IsParams || (p.RefKind != RefKind.None && !p.Type.IsValueType))
                    throw Error(parameterSite, "Only synchronous ref/in/out/ref readonly value parameters are supported.");
            }
        }
    }

    void CheckStructInterfaces(INamedTypeSymbol type, SyntaxNode site)
    {
        // Structs can satisfy compile-time contracts without gaining an interface object representation.
        bool hasStatic = false;
        foreach (var contract in type.AllInterfaces)
        {
            if (!IsScriptSymbol(contract)) throw Error(site, $"Unsupported interface '{contract}'.");
            foreach (var member in contract.GetMembers().OfType<IMethodSymbol>())
            {
                if (!member.IsStatic)
                    throw Error(site, "Structs require static-only interfaces. Struct boxing is unsupported.");
                hasStatic = true;
            }
        }
        if (!hasStatic) throw Error(site, "Structs require a static interface member. Struct boxing is unsupported.");
    }

    static void CheckMethod(IMethodSymbol method)
    {
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or
            MethodKind.Constructor or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove or
            MethodKind.UserDefinedOperator or MethodKind.Conversion) ||
            method.IsAsync || method.IsExtern ||
            method.IsOverride && method.OverriddenMethod?.ContainingType.SpecialType != SpecialType.None ||
            method.IsVararg || method.RefKind != RefKind.None ||
            method.IsPartialDefinition || method.PartialDefinitionPart != null)
            throw Error(Site(method), $"Unsupported method declaration '{method}'.");
    }

    SemanticModel Model(SyntaxNode site) => models[site.SyntaxTree];

    public static INamedTypeSymbol? BaseClass(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Class && type.BaseType?.SpecialType != SpecialType.System_Object
            ? type.BaseType : null;

    // Static interface members bind during specialization. Delegate Invoke
    // dispatches through its invocation list, independently of class slots.
    public static bool HasVirtualSlot(IMethodSymbol method) =>
        !method.IsStatic && method.MethodKind != MethodKind.DelegateInvoke &&
        (method.IsVirtual || method.IsOverride || method.IsAbstract);

    public static bool VisibleToDerivedModule(ISymbol member) => member.DeclaredAccessibility is
        Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;

    public static bool Linkable(IMethodSymbol method) => VisibleToDerivedModule(method) ||
        method.IsStatic && !method.OriginalDefinition.ExplicitInterfaceImplementations.IsEmpty;

    public bool IsView(ITypeSymbol? type) => type is INamedTypeSymbol named &&
        (SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, span) ||
         SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, readOnlySpan));

    public bool FrameworkDelegate(INamedTypeSymbol type) => type.TypeKind == TypeKind.Delegate &&
        type.Name is "Action" or "Func" or "Predicate" or "Comparison" or "Converter" &&
        SymbolEqualityComparer.Default.Equals(type.ContainingNamespace, MathF!.ContainingNamespace);

    // Delegate nodes carry the exact runtime type used by multicast operations.
    // Roslyn can bind a conversion without an explicit conversion operation.
    public void CheckDelegateVariance(ITypeSymbol from, ITypeSymbol to, SyntaxNode? site)
    {
        // A type test against an unrelated nominal delegate can simply fail.
        if (from.TypeKind == TypeKind.Delegate && to.TypeKind == TypeKind.Delegate &&
            !SymbolEqualityComparer.Default.Equals(from, to) && Compilation.ClassifyConversion(from, to).IsReference)
            throw Error(site, "Delegate variance conversions are unsupported.");
    }

    public void CheckStandardConversion(ITypeSymbol from, ITypeSymbol to, SyntaxNode site)
    {
        if (from.IsValueType && to.IsReferenceType)
            throw Error(site, "Struct boxing is unsupported.");
        if (from.IsReferenceType && to.IsValueType)
            throw Error(site, "Struct unboxing is unsupported.");
        CheckDelegateVariance(from, to, site);
    }

    public static bool FloatPair(ITypeSymbol type) => type is INamedTypeSymbol
    {
        IsTupleType: true,
        TupleElements: [{ Type.SpecialType: SpecialType.System_Single }, { Type.SpecialType: SpecialType.System_Single }]
    };

    public void RequireType(ITypeSymbol type, SyntaxNode? site, bool allowView = false)
    {
        if (FloatPair(type)) return;
        if (Scalar(type) != SpecialType.None && (type.TypeKind != TypeKind.Enum ||
            Layouts.Types.ContainsKey((INamedTypeSymbol)type))) return;
        if (type is INamedTypeSymbol { IsStatic: false } named &&
            Layouts.Types.ContainsKey((INamedTypeSymbol)Substitution.RuntimeType(named))) return;
        if (allowView && IsView(type))
        {
            var element = ((INamedTypeSymbol)type).TypeArguments[0];
            RequireType(element, site);
            if (Layouts.ReferencesOf(element).Count == 0) return;
        }
        throw Error(site, $"Unsupported script type '{type}'.");
    }

    public byte[] ReferenceAssembly()
    {
        using var output = new MemoryStream();
        var result = Compilation.Emit(output, options: new EmitOptions(metadataOnly: true, includePrivateMembers: false));
        CheckDiagnostics(result.Diagnostics);
        return output.ToArray();
    }

    static void CheckDiagnostics(IEnumerable<Diagnostic> diagnostics)
    {
        var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0)
            throw new CompileException(string.Join(Environment.NewLine, errors.Select(d => d.ToString())));
    }

    public static SyntaxNode Site(ISymbol symbol) => symbol switch
    {
        IFieldSymbol { AssociatedSymbol: IPropertySymbol property } => Site(property),
        { IsImplicitlyDeclared: true } => Site(symbol.ContainingType),
        _ => symbol.DeclaringSyntaxReferences[0].GetSyntax()
    };

    public static Exception Error(SyntaxNode? site, string message)
    {
        if (site == null) return new CompileException($"error SS0001: {message}");
        var location = site.GetLocation().GetLineSpan();
        var pos = location.StartLinePosition;
        return new CompileException($"{location.Path}({pos.Line + 1},{pos.Character + 1}): error SS0001: {message}");
    }

    public static SpecialType Scalar(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { EnumUnderlyingType: { } underlying }) type = underlying;
        return type.SpecialType switch
        {
            SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte or
            SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or
            SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64 or
            SpecialType.System_Single or SpecialType.System_Double => type.SpecialType,
            _ => SpecialType.None
        };
    }
}
