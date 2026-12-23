using System.Buffers.Binary;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
    public static readonly SymbolDisplayFormat FullName = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters);

    public Dictionary<INamedTypeSymbol, TypeLayout> Types { get; } = new(SymbolEqualityComparer.Default);
    public Dictionary<INamedTypeSymbol, TypeDefinition> ImportedTypes { get; } = new(SymbolEqualityComparer.Default);
    public Dictionary<IFieldSymbol, int> Offsets { get; } = new(SymbolEqualityComparer.Default);
    public Dictionary<INamedTypeSymbol, GenericStorage> GenericStatics { get; } = new(SymbolEqualityComparer.Default);
    public TypeLayout Statics { get; }
    public byte[] InitialData { get; }

    public Layouts(Compiler compiler)
    {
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
            foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
            {
                if (field.IsConst || field.IsImplicitlyDeclared ||
                    !VisibleToDerivedModule(field) && field.DeclaringSyntaxReferences.IsEmpty) continue;
                var slot = field.IsStatic ? staticsByName.GetValueOrDefault(definition.Name + "." + field.Name)
                    : fields.GetValueOrDefault(field.Name);
                if (slot == null || field.Type.ToDisplayString(FullName) != slot.Type)
                    throw new CompileException($"Layout mismatch for '{field}'.");
                Offsets.Add(field, slot.Offset);
            }
        }

        var instances = new Dictionary<INamedTypeSymbol, List<IFieldSymbol>>(SymbolEqualityComparer.Default);
        var statics = new List<IFieldSymbol>();
        var genericFields = new Dictionary<INamedTypeSymbol, List<IFieldSymbol>>(SymbolEqualityComparer.Default);
        foreach (var type in compiler.Types)
        {
            var shared = type.IsGenericType ? new List<IFieldSymbol>() : statics;
            var binding = new Substitution(type);
            var fields = new List<IFieldSymbol>();
            instances.Add(type, fields);
            if (Site(type) is not TypeDeclarationSyntax declaration) continue;
            var model = compiler.Model(declaration);
            foreach (var member in declaration.Members.OfType<FieldDeclarationSyntax>())
            {
                if (member.Modifiers.Any(SyntaxKind.ConstKeyword)) continue;
                foreach (var variable in member.Declaration.Variables)
                {
                    var field = binding.Member((IFieldSymbol)model.GetDeclaredSymbol(variable)!);
                    (field.IsStatic ? shared : fields).Add(field);
                }
            }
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
                _ => Arrange(instances[type], isStatic: false, prefix)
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

        TypeLayout Arrange(List<IFieldSymbol> fields, bool isStatic, TypeLayout? prefix = null)
        {
            // A base reference points at the same payload. Hidden fields retain distinct declaring symbols.
            int end = prefix?.Size ?? 0, alignment = prefix?.Alignment ?? 1;
            var metadata = new List<FieldLayout>(fields.Count);
            var references = prefix == null ? [] : new List<int>(prefix.References);
            foreach (var field in fields)
            {
                var slot = Primitive(field.Type.SpecialType);
                if (slot is null)
                {
                    if (field.Type is not INamedTypeSymbol named ||
                        (!instances.ContainsKey(named) && !Types.ContainsKey(named)))
                        throw Error(Site(field), $"Unsupported field type '{field.Type}'.");
                    // Only by-value edges expand a definition. Roslyn rejects cycles along these edges.
                    slot = named.IsReferenceType ? Reference : Define(named);
                }

                int offset = Align(end, slot.Alignment);
                if (slot.Size > MaxSize - offset)
                    throw Error(Site(field), "Field storage exceeds the 16 MiB layout limit.");
                Offsets.Add(field, offset);
                string name = isStatic ? field.ContainingType.ToDisplayString(FullName) + "." + field.Name : field.Name;
                metadata.Add(new FieldLayout(field.Type.ToDisplayString(FullName), name, offset,
                    field.Type.SpecialType == SpecialType.None ? field.Type.ContainingAssembly.Name : null));
                foreach (int reference in slot.References)
                    references.Add(offset + reference);
                alignment = Math.Max(alignment, slot.Alignment);
                end = offset + slot.Size;
            }
            int size = Align(isStatic ? end : Math.Max(1, end), alignment);
            return new TypeLayout(size, alignment, references, metadata);
        }
    }

    public int SizeOf(ITypeSymbol type) => Storage(type).Size;
    public int AlignmentOf(ITypeSymbol type) => Storage(type).Alignment;
    public IReadOnlyList<int> ReferencesOf(ITypeSymbol type) => Storage(type).References;

    TypeLayout Storage(ITypeSymbol type) =>
        Primitive(type.SpecialType) ?? (type.IsReferenceType ? Reference : Types[(INamedTypeSymbol)type]);

    static TypeLayout? Primitive(SpecialType type) => type switch
    {
        SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte => Byte,
        SpecialType.System_Int16 or SpecialType.System_UInt16 => HalfWord,
        SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Single => Word,
        SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Double => DoubleWord,
        _ => null
    };

    static int Align(int value, int alignment) => (value + alignment - 1) & -alignment;

    void Initialize(List<IFieldSymbol> fields, Compiler compiler, byte[] bytes)
    {
        foreach (var field in fields)
        {
            var declaration = (VariableDeclaratorSyntax)Site(field);
            if (declaration.Initializer is not { } initializer) continue;

            // The initializer operation includes the conversion to the declared field type.
            var model = compiler.Model(initializer);
            var value = ((IFieldInitializerOperation)model.GetOperation(initializer)!).Value;
            if (value is IDefaultValueOperation) continue;
            if (!value.ConstantValue.HasValue)
            {
                // After specialization, identity and reference conversions preserve
                // the zero representation of default. Boxing and unboxing do not.
                if (value is IConversionOperation { OperatorMethod: null, Operand: IDefaultValueOperation operand })
                {
                    if (operand.Type == null) continue;
                    var from = new Substitution(field.ContainingType).Type(operand.Type);
                    if (SymbolEqualityComparer.Default.Equals(from, field.Type) ||
                        from.IsReferenceType && field.Type.IsReferenceType) continue;
                    CheckBoxing(from, field.Type, initializer);
                }
                throw Error(initializer, "Static fields require a constant initializer or default.");
            }

            var data = bytes.AsSpan(Offsets[field]);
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
                default: throw Error(initializer, "Unsupported static field initializer.");
            }
        }
    }
}
