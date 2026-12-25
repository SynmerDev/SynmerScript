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
            throw Compiler.Error(function.Body?.Syntax ?? method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(),
                "Method frame exceeds 16 MiB.");
        frameSize = start + Size(type);
        // A view stores address, length and the heap owner that keeps the interior address valid.
        foreach (int offset in RootOffsets(type))
        {
            roots.Add(start + offset);
            if (temporary) temporaryRoots.Add(start + offset);
        }
        return new(type, Add(Get("$frame"), start));
    }

    void DeclareLocals(List<ScriptLocal> declarations)
    {
        foreach (var (variable, type, site) in declarations)
        {
            compiler.RequireType(type, site, allowView: true);
            if (variable.RefKind != RefKind.None) throw Error(site, "Ref locals are unsupported.");
            Slot slot;
            if (compiler.Captured(variable))
            {
                slot = DeclareCell(type, out var root);
                cellRoots.Add(variable, root);
            }
            else if (Scalar(type) != None && !compiler.NeedsAddress(variable))
                slot = new(type, Temp(Representation(type)), Local: true);
            else slot = Allocate(type, temporary: false);
            variables.Add(variable, slot);
        }
    }

    string WriteLocal(ILocalSymbol local, IOperation value, bool initializing)
    {
        var slot = variables[local];
        if (Aggregate(slot.Type) && Independent()) return Value(value, slot);
        return Store(slot, Value(value));

        bool Independent()
        {
            // An existing value must keep its roots until the RHS finishes. Views
            // can also alias its inline storage without naming the local.
            if (!initializing && (compiler.Captured(local) || RootOffsets(slot.Type).Count != 0)) return false;
            foreach (var op in value.DescendantsAndSelf())
            {
                if (op is ILocalReferenceOperation r && SymbolEqualityComparer.Default.Equals(r.Local, local)) return false;
                if (!initializing && compiler.IsView(op.Type)) return false;
            }
            return true;
        }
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
        or IInstanceReferenceOperation or IFieldReferenceOperation or IEventReferenceOperation or IInlineArrayAccessOperation ||
        op is IPropertyReferenceOperation { Property.IsIndexer: true } p && compiler.IsView(p.Instance?.Type);

    Slot Location(IOperation op, string? owner = null)
    {
        switch (op)
        {
            case ILocalReferenceOperation local: return Variable(local.Local);
            case IParameterReferenceOperation p: return Variable(p.Parameter);
            case IInstanceReferenceOperation instance:
                return new(Closed(instance.Type!), Receiver(instance));
            case IFieldReferenceOperation { Field.CorrespondingTupleField: { } element } tuple:
                var type = (INamedTypeSymbol)Closed(tuple.Instance!.Type!);
                compiler.Layouts.Tuple(type, tuple.Syntax);
                var item = type.GetMembers(element.Name)[0];
                return new(Closed(tuple.Type!), Add(StorageAddress(tuple.Instance, owner), compiler.Layouts.OffsetOf(item)));
            case IMemberReferenceOperation field when field.Member is IFieldSymbol or IEventSymbol:
                var symbol = binding.Member(field.Member);
                if (!compiler.Layouts.Offsets.TryGetValue(symbol, out int offset))
                    throw Error(op.Syntax, $"Unsupported field '{symbol}'.");
                string address;
                if (field.Instance == null) address = module.StaticBase(symbol.ContainingType);
                else if (Closed(field.Instance.Type!).IsReferenceType)
                {
                    address = Value(field.Instance);
                    if (field.Instance is not IConditionalAccessInstanceOperation) address = NonNull(address);
                    if (owner != null) address = $"(local.tee {owner} {address})";
                }
                else address = StorageAddress(field.Instance, owner);
                return new(Compiler.StorageType(symbol), Add(address, offset));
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

        Slot Variable(ISymbol symbol)
        {
            var slot = variables[symbol];
            return owner != null && compiler.Captured(symbol)
                ? slot with { Place = $"(local.tee {owner} {slot.Place})" } : slot;
        }
    }

    string StorageAddress(IOperation op, string? owner = null) =>
        IsLocation(op) ? Location(op, owner).Place : Value(op);

    string Receiver(IInstanceReferenceOperation op) => op.ReferenceKind == InstanceReferenceKind.ImplicitReceiver
        ? initializerReceiver ?? throw Error(op.Syntax, "Invalid initializer receiver.") : thisReceiver;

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

    string View(IConversionOperation conversion, Slot? destination)
    {
        var input = conversion.Operand;
        if (compiler.IsView(input.Type)) return Value(input, destination);
        if (Closed(input.Type!) is not INamedTypeSymbol named || !compiler.Layouts.Types.TryGetValue(named, out var layout)
            || layout.Length == 0 || !IsLocation(input))
            throw Error(input.Syntax, "Views require inline array storage or another view.");
        var slot = destination ?? Allocate(Closed(conversion.Type!));
        var owner = Temp("i32");
        var setup = $"""
            (local.set {owner} (i32.const 0))
            (i32.store {slot.Place} {Location(input, owner).Place})
            (i32.store offset=4 {slot.Place} {I32(layout.Length)})
            (i32.store offset=8 {slot.Place} {Get(owner)})
            """;
        return destination == null ? Block("i32", $"{setup} {slot.Place}") : setup;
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
            var input = slot;
            if (postfix)
            {
                var old = Read(slot);
                if (slot.Type.IsReferenceType) old = Protect(slot.Type, old);
                setup += $" (local.set {result} {old})";
                // Postfix operators borrow or copy the saved value, never the writeback location.
                input = Aggregate(slot.Type) ? new(slot.Type, Get(result)) : new(slot.Type, result, Local: true);
            }
            write = Increment(inc, input);
        }
        else if (op is ICompoundAssignmentOperation compound)
            write = CompoundOperator(compound, slot);
        else
            write = Value(rhs!);
        if (!postfix)
        {
            if (setter.Length != 0 && slot.Type.IsReferenceType && op is ICompoundAssignmentOperation or IIncrementOrDecrementOperation)
                write = Protect(slot.Type, write);
            write = $"(local.tee {result} {write})";
        }
        var assign = $"{Store(slot, write)} {setter} {Get(result)}";
        if (op is ICoalesceAssignmentOperation)
            assign = Coalesce(Read(slot), Block(wasm, assign));
        return Block(wasm, $"{setup} {assign}");
    }
}
