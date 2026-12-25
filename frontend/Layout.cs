using System.Buffers.Binary;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using static SynmerScript.Compiler;

namespace SynmerScript;

internal sealed record FieldLayout(string Type, string Name, int Offset, string? Module);

internal sealed record TypeLayout(int Size, int Alignment, IReadOnlyList<int> References,
    IReadOnlyList<FieldLayout> Fields, int Length = 0, int Stride = 0);

internal sealed class Layouts
{
    const int MaxSize = 16 * 1024 * 1024;
    static readonly TypeLayout Byte = new(1, 1, [], []);
    static readonly TypeLayout HalfWord = new(2, 2, [], []);
    static readonly TypeLayout Word = new(4, 4, [], []);
    static readonly TypeLayout DoubleWord = new(8, 8, [], []);
    static readonly TypeLayout Reference = new(4, 4, [0], []);
    // A delegate node holds a target reference, a function table index and the next node.
    static readonly TypeLayout Delegate = new(12, 4, [0, 8], []);
    public static readonly SymbolDisplayFormat FullName = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters);

    public Dictionary<INamedTypeSymbol, TypeLayout> Types { get; } = new(SymbolEqualityComparer.Default);
    public Dictionary<INamedTypeSymbol, TypeDefinition> ImportedTypes { get; } = new(SymbolEqualityComparer.Default);
    // Key storage by the source member that can name it, including auto-properties.
    public Dictionary<ISymbol, int> Offsets { get; } = new(SymbolEqualityComparer.Default);
    public Dictionary<INamedTypeSymbol, GenericStorage> GenericStatics { get; } = new(SymbolEqualityComparer.Default);
    public TypeLayout Statics { get; }
    public byte[] InitialData { get; }

    public Layouts(Compiler compiler)
    {
        Types.Add(compiler.MidpointRounding, Word);
        foreach (var (assembly, reference) in compiler.References)
        {
            var staticsByName = reference.Interface.Statics.Fields.ToDictionary(field => field.Name);
            foreach (var definition in reference.Interface.Types)
            {
                if (definition.Generic != null) continue;
                var type = assembly.GetTypeByMetadataName(definition.MetadataName);
                if (type != null) Import(type, definition, staticsByName);
            }
        }
        foreach (var (type, import) in compiler.ImportedInstances)
            Import(type, import.Definition, import.Definition.Generic!.Statics?.Layout.Fields.ToDictionary(f => f.Name) ?? []);

        void Import(INamedTypeSymbol type, TypeDefinition definition, Dictionary<string, FieldLayout> staticsByName)
        {
            if (definition.Kind == "class" && definition.Class?.Methods == null)
                throw new CompileException($"Missing class metadata for '{type}'.");
            if (type.TypeKind == TypeKind.Interface && (definition.Kind != "interface" || definition.InterfaceMethods == null))
                throw new CompileException($"Invalid interface metadata for '{type}'.");
            ImportedTypes.Add(type, definition);
            Types.Add(type, definition.Layout);
            var fields = definition.Layout.Fields.ToDictionary(field => field.Name);
            foreach (var field in StorageFields(type))
            {
                if (!VisibleToDerivedModule(field) && type.DeclaringSyntaxReferences.IsEmpty) continue;
                var slot = field.IsStatic ? staticsByName.GetValueOrDefault(definition.Name + "." + field.Name)
                    : fields.GetValueOrDefault(field.Name);
                if (slot == null || StorageType(field).ToDisplayString(FullName) != slot.Type)
                    throw new CompileException($"Layout mismatch for '{field}'.");
                Offsets.Add(Key(field), slot.Offset);
            }
        }

        var instances = new Dictionary<INamedTypeSymbol, List<ISymbol>>(SymbolEqualityComparer.Default);
        var statics = new List<ISymbol>();
        var genericFields = new Dictionary<INamedTypeSymbol, List<ISymbol>>(SymbolEqualityComparer.Default);
        foreach (var type in compiler.Types)
        {
            var shared = type.IsGenericType ? new List<ISymbol>() : statics;
            var fields = new List<ISymbol>();
            instances.Add(type, fields);
            if (type.TypeKind == TypeKind.Enum) continue;
            foreach (var field in StorageFields(type))
                (field.IsStatic ? shared : fields).Add(field);
            if (type.IsGenericType && shared.Count > 0) genericFields.Add(type, shared);
        }

        foreach (var type in compiler.Types)
            Define(type);
        foreach (var (type, fields) in genericFields)
        {
            var layout = Arrange(fields, isStatic: true);
            var data = new byte[layout.Size];
            Initialize(fields, compiler, data);
            GenericStatics.Add(type, new(layout, data));
        }
        Statics = Arrange(statics, isStatic: true);
        InitialData = new byte[Statics.Size];
        Initialize(statics, compiler, InitialData);

        TypeLayout Define(INamedTypeSymbol type)
        {
            if (Types.TryGetValue(type, out var cached))
                return cached;

            TypeLayout? prefix = null;
            if (BaseClass(type) is { } parent)
            {
                if (!instances.ContainsKey(parent) && !Types.ContainsKey(parent))
                    throw Error(Site(type), $"Unsupported base class '{parent}'.");
                prefix = Define(parent);
            }
            var layout = type.TypeKind switch
            {
                TypeKind.Enum => Primitive(Scalar(type))!,
                TypeKind.Interface => Reference,
                TypeKind.Delegate => Delegate,
                _ => Arrange(instances[type], isStatic: false, prefix, Resolve)
            };
            foreach (var attribute in type.GetAttributes())
            {
                if (attribute.AttributeClass?.SpecialType != SpecialType.System_Runtime_CompilerServices_InlineArrayAttribute)
                    continue;

                // Roslyn enforces a single instance field and a positive constant length.
                int length = (int)attribute.ConstructorArguments[0].Value!;
                if (layout.References.Count != 0)
                    throw Error(attribute.ApplicationSyntaxReference!.GetSyntax(),
                        "Inline array elements cannot contain managed references.");
                if (length > MaxSize / layout.Size)
                    throw Error(attribute.ApplicationSyntaxReference!.GetSyntax(),
                        "Inline array exceeds the 16 MiB layout limit.");
                layout = layout with { Length = length, Stride = layout.Size, Size = length * layout.Size };
            }
            Types.Add(type, layout);
            return layout;
        }

        // Only by-value edges expand a definition. Roslyn rejects cycles along these edges.
        TypeLayout? Resolve(INamedTypeSymbol type) =>
            !instances.ContainsKey(type) ? null : type.IsReferenceType ? Reference : Define(type);
    }

    // Roslyn exposes the logical sequence even when ValueTuple uses a nested Rest.
    public TypeLayout Tuple(INamedTypeSymbol type, SyntaxNode? site, Func<INamedTypeSymbol, TypeLayout?>? resolve = null)
    {
        if (Types.TryGetValue(type, out var cached)) return cached;
        if (type.TupleElements.Length < 2) throw Error(site, $"Unsupported script type '{type}'.");
        var layout = Arrange(type.TupleElements, isStatic: false, resolve: resolve, tupleSite: site);
        Types.Add(type, layout);
        return layout;
    }

    TypeLayout Arrange(IReadOnlyList<ISymbol> fields, bool isStatic, TypeLayout? prefix = null,
        Func<INamedTypeSymbol, TypeLayout?>? resolve = null, SyntaxNode? tupleSite = null)
    {
        // A base reference points at the same payload. Hidden fields retain distinct declaring symbols.
        int end = prefix?.Size ?? 0, alignment = prefix?.Alignment ?? 1;
        var metadata = new List<FieldLayout>(fields.Count);
        var references = prefix == null ? [] : new List<int>(prefix.References);
        foreach (var field in fields)
        {
            SyntaxNode? FieldSite() => field.ContainingType.IsTupleType ? tupleSite : Site(field);
            var type = StorageType(field);
            var slot = Primitive(type.SpecialType);
            if (slot == null && type is INamedTypeSymbol named)
            {
                if (named.IsTupleType) slot = Tuple(named, FieldSite(), resolve);
                else if (Types.TryGetValue(named, out var layout)) slot = named.IsReferenceType ? Reference : layout;
                else slot = resolve?.Invoke(named);
            }
            if (slot == null) throw Error(FieldSite(), $"Unsupported field type '{type}'.");

            int offset = Align(end, slot.Alignment);
            if (slot.Size > MaxSize - offset)
                throw Error(FieldSite(), "Field storage exceeds the 16 MiB layout limit.");
            Offsets.Add(Key(field), offset);
            string name = isStatic ? field.ContainingType.ToDisplayString(FullName) + "." + field.Name : field.Name;
            metadata.Add(new FieldLayout(type.ToDisplayString(FullName), name, offset,
                type.SpecialType == SpecialType.None ? type.ContainingAssembly.Name : null));
            foreach (int reference in slot.References)
                references.Add(offset + reference);
            alignment = Math.Max(alignment, slot.Alignment);
            end = offset + slot.Size;
        }
        int size = Align(isStatic ? end : Math.Max(1, end), alignment);
        return new TypeLayout(size, alignment, references, metadata);
    }

    static ISymbol Key(ISymbol field) => (field as IFieldSymbol)?.AssociatedSymbol ?? field;
    public int OffsetOf(ISymbol field) => Offsets[Key(field)];
    public int SizeOf(ITypeSymbol type) => Storage(type).Size;
    public int AlignmentOf(ITypeSymbol type) => Storage(type).Alignment;
    public IReadOnlyList<int> ReferencesOf(ITypeSymbol type) => Storage(type).References;

    TypeLayout Storage(ITypeSymbol type)
    {
        if (Primitive(type.SpecialType) is { } scalar) return scalar;
        if (type.IsReferenceType) return Reference;
        var named = (INamedTypeSymbol)Substitution.RuntimeType(type);
        return named.IsTupleType ? Tuple(named, null) : Types[named];
    }

    static TypeLayout? Primitive(SpecialType type) => type switch
    {
        SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte => Byte,
        SpecialType.System_Int16 or SpecialType.System_UInt16 => HalfWord,
        SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Single => Word,
        SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Double => DoubleWord,
        _ => null
    };

    static int Align(int value, int alignment) => (value + alignment - 1) & -alignment;

    void Initialize(List<ISymbol> fields, Compiler compiler, byte[] bytes)
    {
        foreach (var field in fields)
        {
            if (compiler.FieldInitializer(field) is not { } init) continue;
            // The initializer operation includes the conversion to the declared field type.
            Write(init.Value, field, StorageType(field), OffsetOf(field));
        }

        void Write(IOperation value, ISymbol field, ITypeSymbol type, int offset)
        {
            if (value is IDefaultValueOperation) return;
            if (type is INamedTypeSymbol { IsTupleType: true } tuple)
            {
                if (value is IConversionOperation { OperatorMethod: null, Operand: ITupleOperation literal })
                    value = literal;
                if (value is ITupleOperation tupleValue)
                {
                    for (int i = 0; i < tupleValue.Elements.Length; ++i)
                    {
                        var item = tuple.TupleElements[i];
                        Write(tupleValue.Elements[i], field, item.Type, offset + OffsetOf(item));
                    }
                    return;
                }
            }
            if (!value.ConstantValue.HasValue)
            {
                // After specialization, identity and reference conversions preserve
                // the zero representation of default. Boxing and unboxing do not.
                if (value is IConversionOperation { OperatorMethod: null, Operand: IDefaultValueOperation operand })
                {
                    if (operand.Type == null) return;
                    var from = new Substitution(field.ContainingType).Type(operand.Type);
                    compiler.CheckStandardConversion(from, type, value.Syntax);
                    if (SymbolEqualityComparer.Default.Equals(from, type) ||
                        from.IsReferenceType && type.IsReferenceType) return;
                }
                throw Error(value.Syntax, "Static fields require a constant initializer or default.");
            }

            var data = bytes.AsSpan(offset);
            switch (value.ConstantValue.Value)
            {
                case null: break;
                case bool b: data[0] = b ? (byte)1 : (byte)0; break;
                case byte b: data[0] = b; break;
                case sbyte b: data[0] = unchecked((byte)b); break;
                case short n: BinaryPrimitives.WriteInt16LittleEndian(data, n); break;
                case ushort n: BinaryPrimitives.WriteUInt16LittleEndian(data, n); break;
                case int n: BinaryPrimitives.WriteInt32LittleEndian(data, n); break;
                case uint n: BinaryPrimitives.WriteUInt32LittleEndian(data, n); break;
                case long n: BinaryPrimitives.WriteInt64LittleEndian(data, n); break;
                case ulong n: BinaryPrimitives.WriteUInt64LittleEndian(data, n); break;
                case float n: BinaryPrimitives.WriteSingleLittleEndian(data, n); break;
                case double n: BinaryPrimitives.WriteDoubleLittleEndian(data, n); break;
                default: throw Error(value.Syntax, "Unsupported static field initializer.");
            }
        }
    }
}
