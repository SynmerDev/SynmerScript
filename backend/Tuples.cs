using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

namespace SynmerScript;

partial class FunctionEmitter
{
    Slot TupleElement(INamedTypeSymbol type, string address, int index)
    {
        var field = type.TupleElements[index];
        return new(field.Type, Add(address, compiler.Layouts.OffsetOf(field)));
    }

    string TupleValue(INamedTypeSymbol type, IReadOnlyList<IOperation> elements, string? destination,
        IObjectOrCollectionInitializerOperation? initializer = null)
    {
        var address = destination ?? Allocate(type).Place;
        var code = new StringBuilder();
        for (int i = 0; i < elements.Count; i++)
        {
            // Named constructor arguments can appear out of field order.
            var argument = elements[i] as IArgumentOperation;
            var slot = TupleElement(type, address, argument?.Parameter!.Ordinal ?? i);
            var value = argument?.Value ?? elements[i];
            code.AppendLine(Aggregate(slot.Type) ? Value(value, slot) : Store(slot, Value(value)));
        }
        if (initializer != null) Initialize(code, address, initializer);
        return destination == null ? Block("i32", $"{code} {address}") : $"(block {code})";
    }

    string ConvertTuple(INamedTypeSymbol from, INamedTypeSymbol to, string value, bool check, SyntaxNode site,
        bool explicitCast, Slot? destination)
    {
        // An element conversion can call script code. Snapshot the source before the first conversion.
        var source = Temp("i32");
        var sourceType = (INamedTypeSymbol)Closed(from);
        var targetType = (INamedTypeSymbol)Closed(to);
        var result = destination ?? Allocate(targetType);
        var code = new StringBuilder($"(local.set {source} {value})");
        for (int i = 0; i < from.TupleElements.Length; i++)
        {
            var input = TupleElement(sourceType, Get(source), i);
            var output = TupleElement(targetType, result.Place, i);
            var sourceElement = from.TupleElements[i].Type;
            var targetElement = to.TupleElements[i].Type;
            if (SymbolEqualityComparer.Default.Equals(sourceElement, targetElement))
                code.AppendLine(Store(output, Aggregate(input.Type) ? input.Place : Read(input)));
            else if (sourceElement is INamedTypeSymbol { IsTupleType: true } nested &&
                     targetElement is INamedTypeSymbol { IsTupleType: true } target)
                code.AppendLine(ConvertTuple(nested, target, input.Place, check, site, explicitCast, output));
            else if (Scalar(sourceElement) != None && Scalar(targetElement) != None)
                code.AppendLine(Store(output, StandardConversion(input.Type, output.Type, Read(input), check, site)));
            else
            {
                var conversion = compiler.TupleConversion(sourceElement, targetElement, site, explicitCast);
                code.AppendLine(Store(output, Converted(conversion, input.Type, output.Type, Read(input), check, site)));
            }
        }
        return destination == null ? Block("i32", $"{code} {result.Place}") : $"(block {code})";
    }

    string CompareTuples(ITupleBinaryOperation op)
    {
        // Both operand expressions run in full. Only the element conversions and comparisons short-circuit.
        var code = new StringBuilder();
        var left = Capture(op.LeftOperand, op.RightOperand.Type);
        var right = Capture(op.RightOperand, op.LeftOperand.Type);
        bool equal = op.OperatorKind == BinaryOperatorKind.Equals;
        var exit = "$tuple" + locals.Count;
        for (int i = 0; i < left.Count; i++)
        {
            var test = CompareElement(op, left[i], right[i]);
            if (equal) test = $"(i32.eqz {test})";
            code.AppendLine($"(if {test} (then (br {exit} {I32(equal ? 0 : 1)})))");
        }
        return $"(block {exit} (result i32) {code} {I32(equal ? 1 : 0)})";

        List<(ITypeSymbol, string)> Capture(IOperation operand, ITypeSymbol? otherType)
        {
            var items = new List<(ITypeSymbol, string)>();
            Visit(operand, otherType);
            return items;

            // An overload can compare a whole nested tuple to a non-tuple operand.
            // An untyped tuple literal containing null can have no type at all.
            static ITypeSymbol? OtherItem(ITypeSymbol? other, int i) =>
                (other as INamedTypeSymbol)?.TupleElements[i].Type;

            void Visit(IOperation part, ITypeSymbol? other)
            {
                var target = part.Type ?? ObjectType;
                // A numeric promotion can wrap a user conversion. Explicit casts belong to the operand.
                CommonConversion? userConversion = null;
                while (part is IConversionOperation { IsImplicit: true } conversion &&
                    (conversion.Operand.Type != null || target.SpecialType == System_Object))
                {
                    if (conversion.OperatorMethod != null) userConversion = conversion.Conversion;
                    part = conversion.Operand;
                }
                if (part is ITupleOperation tuple && other is null or { IsTupleType: true })
                {
                    for (int i = 0; i < tuple.Elements.Length; ++i)
                        Visit(tuple.Elements[i], OtherItem(other, i));
                    return;
                }
                var source = part.Type ?? ObjectType;
                var temp = Temp(Representation(Closed(source)));
                code.AppendLine($"(local.set {temp} {Value(part)})");
                Expand(source, target, Get(temp), other, userConversion);
            }

            void Expand(ITypeSymbol source, ITypeSymbol target, string value, ITypeSymbol? other,
                CommonConversion? bound = null)
            {
                if (source is INamedTypeSymbol { IsTupleType: true } from &&
                    target is INamedTypeSymbol { IsTupleType: true } to && other is null or { IsTupleType: true })
                {
                    var layout = (INamedTypeSymbol)Closed(from);
                    for (int i = 0; i < from.TupleElements.Length; i++)
                    {
                        var slot = TupleElement(layout, value, i);
                        Expand(from.TupleElements[i].Type, to.TupleElements[i].Type,
                            slot.Type.IsTupleType ? slot.Place : Read(slot), OtherItem(other, i));
                    }
                    return;
                }
                if (!SymbolEqualityComparer.Default.Equals(source, target))
                {
                    if (target.SpecialType == System_Object) compiler.CheckStandardConversion(Closed(source), target, op.Syntax);
                    else
                    {
                        var conversion = bound ?? compiler.TupleConversion(source, target, op.Syntax, explicitCast: false);
                        var type = Closed(target);
                        value = Converted(conversion, Closed(source), type, value, false, op.Syntax);
                        if (type.IsReferenceType && conversion.IsUserDefined) value = Protect(type, value);
                    }
                }
                items.Add((target, value));
            }
        }
    }

    string CompareElement(ITupleBinaryOperation op, (ITypeSymbol Type, string Value) left, (ITypeSymbol Type, string Value) right)
    {
        var (a, x) = left;
        var (b, y) = right;
        bool equal = op.OperatorKind == BinaryOperatorKind.Equals;
        if (a.SpecialType == System_Object && b.SpecialType == System_Object)
            return $"(i32.{(equal ? "eq" : "ne")} {x} {y})";
        if (a.TypeKind == TypeKind.Delegate && b.TypeKind == TypeKind.Delegate)
            return DelegateOperation(op.OperatorKind, x, y);
        var scalar = Scalar(a);
        if (scalar != None && scalar == Scalar(b))
            return Operation(op.OperatorKind, Narrow(scalar) ? System_Int32 : scalar, x, y, false, op.Syntax);

        var comparison = compiler.TupleComparison(op, a, b);
        if (comparison?.OperatorMethod is not { ReturnType.SpecialType: System_Boolean } selected)
            throw Error(op.Syntax, $"Unsupported tuple comparison of '{a}' and '{b}'.");
        var method = binding.Method(selected, comparison.ConstrainedToType);
        return CallOperator(method, op.Syntax,
            method.Parameters[0].RefKind == RefKind.None ? x : TemporaryAddress(method.Parameters[0].Type, x),
            method.Parameters[1].RefKind == RefKind.None ? y : TemporaryAddress(method.Parameters[1].Type, y));
    }
}
