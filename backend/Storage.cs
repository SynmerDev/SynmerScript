using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

namespace SynmerScript;

partial class FunctionEmitter
{
    // A slot is either a Wasm local name or an expression computing a byte address.
    readonly record struct Slot(ITypeSymbol Type, string Place, bool Local = false);

    int Size(ITypeSymbol type) => compiler.IsView(type) ? 12 : compiler.Layouts.SizeOf(type);
    IReadOnlyList<int> RootOffsets(ITypeSymbol type) => compiler.IsView(type) ? [8] : compiler.Layouts.ReferencesOf(type);

    Slot Allocate(ITypeSymbol type, bool temporary = true)
    {
        bool view = compiler.IsView(type);
        int align = view ? 4 : compiler.Layouts.AlignmentOf(type);
        int start = (frameSize + align - 1) & -align;
        if (start > 16 * 1024 * 1024 - Size(type))
            throw Error(Compiler.Site(method), "Method frame exceeds 16 MiB.");
        frameSize = start + Size(type);
        // A view stores address, length and the heap owner that keeps the interior address valid.
        foreach (int offset in RootOffsets(type))
        {
            roots.Add(start + offset);
            if (temporary) temporaryRoots.Add(start + offset);
        }
        return new(type, Add(Get("$frame"), start));
    }

    string Declare(ILocalSymbol variable, SyntaxNode site, string? initialValue)
    {
        var type = Closed(variable.Type);
        compiler.RequireType(type, site, allowView: true);
        if (variable.RefKind != RefKind.None) throw Error(site, "Ref locals are unsupported.");
        if (variable.IsConst) return "";
        var slot = Scalar(type) != None && !addressTaken.Contains(variable)
            ? new(type, Temp(Representation(type)), Local: true) : Allocate(type, temporary: false);
        variables.Add(variable, slot);
        return initialValue == null ? "" : Store(slot, initialValue);
    }

    string Store(Slot target, string value)
    {
        if (target.Local) return $"(local.set {target.Place} {value})";
        if (Aggregate(target.Type)) return $"(memory.copy {target.Place} {value} {I32(Size(target.Type))})";
        var suffix = Size(target.Type) switch { 1 => "8", 2 => "16", _ => "" };
        return $"({Representation(target.Type)}.store{suffix} {target.Place} {value})";
    }

    string Read(Slot slot) => slot.Local ? Get(slot.Place) : ReadAddress(slot.Type, slot.Place);

    string ReadAddress(ITypeSymbol type, string address)
    {
        if (Aggregate(type))
        {
            var copy = Allocate(type);
            return Block("i32", $"{Store(copy, address)} {copy.Place}");
        }
        var suffix = Scalar(type) switch
        {
            System_Boolean or System_Byte => "8_u",
            System_SByte => "8_s",
            System_UInt16 => "16_u",
            System_Int16 => "16_s",
            _ => ""
        };
        return $"({Representation(type)}.load{suffix} {address})";
    }

    string Protect(ITypeSymbol type, string reference)
    {
        var root = Allocate(type);
        return Block("i32", $"{Store(root, reference)} {Read(root)}");
    }

    string NonNull(string value)
    {
        var temp = Temp("i32");
        return Block("i32", $"(if (i32.eqz (local.tee {temp} {value})) (then unreachable)) {Get(temp)}");
    }

    bool IsLocation(IOperation op) => op is ILocalReferenceOperation or IParameterReferenceOperation
        or IInstanceReferenceOperation or IFieldReferenceOperation or IInlineArrayAccessOperation ||
        op is IPropertyReferenceOperation { Property.IsIndexer: true } p && compiler.IsView(p.Instance?.Type);

    Slot Location(IOperation op, string? owner = null)
    {
        switch (op)
        {
            case ILocalReferenceOperation local: return variables[local.Local];
            case IParameterReferenceOperation p: return variables[p.Parameter];
            case IInstanceReferenceOperation instance:
                return new(Closed(instance.Type!), Receiver(instance));
            case IFieldReferenceOperation field:
                var symbol = binding.Member(field.Field);
                if (!compiler.Layouts.Offsets.TryGetValue(symbol, out int offset))
                    throw Error(op.Syntax, $"Unsupported field '{field.Field}'.");
                string address;
                if (field.Instance == null) address = module.StaticBase(symbol.ContainingType);
                else if (Closed(field.Instance.Type!).IsReferenceType)
                {
                    address = NonNull(Value(field.Instance));
                    if (owner != null) address = $"(local.tee {owner} {address})";
                }
                else address = StorageAddress(field.Instance, owner);
                return new(symbol.Type, Add(address, offset));
            case IInlineArrayAccessOperation inline:
                var layout = compiler.Layouts.Types[(INamedTypeSymbol)Closed(inline.Instance.Type!)];
                return Element(op, StorageAddress(inline.Instance, owner), I32(layout.Length), inline.Argument);
            case IPropertyReferenceOperation { Property.IsIndexer: true } index:
                var view = Temp("i32");
                var capture = $"(local.set {view} {Value(index.Instance!)})";
                if (owner != null) capture += $" (local.set {owner} (i32.load offset=8 {Get(view)}))";
                var data = Block("i32", $"{capture} (i32.load {Get(view)})");
                return Element(op, data, $"(i32.load offset=4 {Get(view)})", index.Arguments[0].Value);
            default:
                throw Error(op.Syntax, $"Unsupported storage location '{op.Kind}'.");
        }
    }

    string StorageAddress(IOperation op, string? owner = null) =>
        IsLocation(op) ? Location(op, owner).Place : Value(op);

    string Receiver(IInstanceReferenceOperation op) => op.ReferenceKind == InstanceReferenceKind.ImplicitReceiver
        ? initializerReceiver ?? throw Error(op.Syntax, "Invalid initializer receiver.") : Get("$this");

    Slot Element(IOperation op, string data, string length, IOperation index)
    {
        if (index.Type?.SpecialType != System_Int32)
            throw Error(index.Syntax, "Indices must be int.");
        var start = Temp("i32");
        var i = Temp("i32");
        var type = Closed(op.Type!);
        var location = Block("i32", $"""
            (local.set {start} {data})
            (local.set {i} {Value(index)})
            (if (i32.ge_u {Get(i)} {length}) (then unreachable))
            (i32.add {Get(start)} (i32.mul {Get(i)} {I32(Size(type))}))
            """);
        return new(type, location);
    }

    string View(IConversionOperation conversion)
    {
        var input = conversion.Operand;
        if (compiler.IsView(input.Type)) return Value(input);
        if (Closed(input.Type!) is not INamedTypeSymbol named || !compiler.Layouts.Types.TryGetValue(named, out var layout)
            || layout.Length == 0 || !IsLocation(input))
            throw Error(input.Syntax, "Views require inline array storage or another view.");
        var slot = Allocate(Closed(conversion.Type!));
        var owner = Temp("i32");
        return Block("i32", $"""
            (local.set {owner} (i32.const 0))
            (i32.store {slot.Place} {Location(input, owner).Place})
            (i32.store offset=4 {slot.Place} {I32(layout.Length)})
            (i32.store offset=8 {slot.Place} {Get(owner)})
            {slot.Place}
            """);
    }

    string Assign(IOperation op, IOperation target, IOperation? rhs)
    {
        if (target is IDiscardOperation) return Value(rhs!);
        if (target is IPropertyReferenceOperation property && !IsLocation(property))
            return PropertySet(property, op, rhs);
        return Update(Location(target), op, rhs);
    }

    string Update(Slot slot, IOperation op, IOperation? rhs, string setter = "")
    {
        var wasm = Representation(slot.Type);
        var setup = "";
        if (!slot.Local)
        {
            var addr = Temp("i32");
            setup = $"(local.set {addr} {slot.Place})";
            slot = slot with { Place = Get(addr) };
        }
        var result = Temp(wasm);
        string write;
        var postfix = false;
        if (op is IIncrementOrDecrementOperation inc)
        {
            postfix = inc.IsPostfix;
            if (postfix) setup += $" (local.set {result} {Read(slot)})";
            write = Increment(inc, postfix ? Get(result) : Read(slot));
        }
        else if (op is ICompoundAssignmentOperation compound)
            write = Compound(compound, Read(slot), Value(rhs!));
        else
            write = Value(rhs!);
        if (!postfix) write = $"(local.tee {result} {write})";
        var assign = $"{Store(slot, write)} {setter} {Get(result)}";
        if (op is ICoalesceAssignmentOperation)
            assign = Coalesce(Read(slot), Block(wasm, assign));
        return Block(wasm, $"{setup} {assign}");
    }
}
