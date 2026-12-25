using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

namespace SynmerScript;

partial class FunctionEmitter
{
    // Wasm evaluates operands in parameter order. Operators have no named or optional arguments.
    string CallOperator(IMethodSymbol target, SyntaxNode site, params string[] args) =>
        Call(target, site, "", new(), args, false);

    string Operator(IMethodSymbol target, SyntaxNode site, IOperation left, IOperation? right = null,
        string? destination = null)
    {
        var first = Argument(target.Parameters[0], left);
        string[] args = right == null ? [first] : [first, Argument(target.Parameters[1], right)];
        return Call(target, site, "", new(), args, false, destination);
    }

    string ConditionalOperator(IBinaryOperation op, IMethodSymbol method)
    {
        var target = binding.Method(method, op.ConstrainedToType);
        var type = target.Parameters[0].Type;
        var (truth, conversion) = compiler.TruthOperator(op);
        var test = binding.Method(truth, op.ConstrainedToType);
        var temp = Temp("i32");
        var left = Get(temp);
        var capture = $"(local.set {temp} {Value(op.LeftOperand)})";
        // The test or its conversion may mutate a by-value copy. Both branches need the original.
        var parameter = (conversion.MethodSymbol ?? test).Parameters[0];
        var input = Aggregate(type) && parameter.RefKind == RefKind.None ? ReadAddress(type, left) : left;
        if (conversion.IsUserDefined)
            input = Converted(conversion, type, test.Parameters[0].Type, input, false, op.Syntax);
        var skip = CallOperator(test, op.Syntax, input);
        var combine = CallOperator(target, op.Syntax, left, Argument(target.Parameters[1], op.RightOperand));
        return Block("i32", $"{capture} (if (result i32) {skip} (then {left}) (else {combine}))");
    }

    string Increment(IIncrementOrDecrementOperation op, Slot slot)
    {
        var scalar = Scalar(slot.Type);
        if (op.OperatorMethod == null && scalar != None) return NumericIncrement(op, scalar, Read(slot));

        var (operand, read, write) = compiler.IncrementConversions(op);
        var target = op.OperatorMethod is { } method ? binding.Method(method, op.ConstrainedToType) : null;
        var result = target == null
            ? NumericIncrement(op, operand.SpecialType, Converted(read, slot, operand, op.IsChecked, op.Syntax))
            : CallOperator(target, op.Syntax, UpdateOperand(read, slot, target.Parameters[0], op.IsChecked, op.Syntax));
        return Converted(write, target?.ReturnType ?? operand, slot.Type, result, op.IsChecked, op.Syntax);
    }

    string UpdateOperand(CommonConversion conversion, Slot slot, IParameterSymbol parameter, bool check, SyntaxNode site)
    {
        if (parameter.RefKind != RefKind.None && conversion.IsIdentity && !slot.Local) return slot.Place;
        var value = Converted(conversion, slot, parameter.Type, check, site);
        return parameter.RefKind == RefKind.None ? value : TemporaryAddress(parameter.Type, value);
    }

    string CompoundOperator(ICompoundAssignmentOperation op, Slot slot)
    {
        if (op.OperatorMethod is { } method)
        {
            var target = binding.Method(method, op.ConstrainedToType);
            var first = target.Parameters[0];
            var left = UpdateOperand(op.InConversion, slot, first, op.IsChecked, op.Syntax);
            if (first.Type.IsReferenceType) left = Protect(first.Type, left);
            var right = Argument(target.Parameters[1], op.Value);
            var result = CallOperator(target, op.Syntax, left, right);
            return Converted(op.OutConversion, target.ReturnType, slot.Type, result, op.IsChecked, op.Syntax);
        }

        if (!op.InConversion.IsUserDefined && !op.OutConversion.IsUserDefined)
            return BuiltIn(slot.Type, Read(slot));

        var types = compiler.BuiltInCompoundTypes(op);
        var operand = Closed(types.Operand);
        var input = Converted(op.InConversion, slot, operand, op.IsChecked, op.Syntax);
        return Converted(op.OutConversion, Closed(types.Result), slot.Type,
            BuiltIn(operand, input), op.IsChecked, op.Syntax);

        string BuiltIn(ITypeSymbol type, string left) => type.TypeKind == TypeKind.Delegate
            ? DelegateOperation(op.OperatorKind, Protect(type, left), Value(op.Value))
            : NumericCompound(op, Scalar(type), left, Value(op.Value));
    }

    // Only an exact in argument can borrow the source. Numeric promotion needs a temporary.
    string Converted(CommonConversion conversion, Slot source, ITypeSymbol to, bool check, SyntaxNode site)
    {
        if (!source.Local && conversion.MethodSymbol is { } method &&
            method.Parameters[0] is { RefKind: not RefKind.None } parameter &&
            SymbolEqualityComparer.Default.Equals(source.Type, Closed(parameter.Type)))
        {
            var target = binding.Method(method, conversion.ConstrainedToType);
            var result = CallOperator(target, site, source.Place);
            return StandardConversion(target.ReturnType, to, result, check, site);
        }
        return Converted(conversion, source.Type, to, Read(source), check, site);
    }

    // A conversion bound outside the operand tree can include standard conversions
    // on both sides of a user-defined call.
    string Converted(CommonConversion conversion, ITypeSymbol from, ITypeSymbol to, string value, bool check, SyntaxNode site)
    {
        if (conversion.MethodSymbol == null) return StandardConversion(from, to, value, check, site);
        var target = binding.Method(conversion.MethodSymbol, conversion.ConstrainedToType);
        return ConvertBy(target, from, to, value, check, site);
    }

    string ConvertBy(IMethodSymbol target, ITypeSymbol from, ITypeSymbol to, string value, bool check, SyntaxNode site)
    {
        var parameter = target.Parameters[0];
        value = StandardConversion(from, parameter.Type, value, check, site);
        if (parameter.RefKind != RefKind.None) value = TemporaryAddress(parameter.Type, value);
        value = CallOperator(target, site, value);
        return StandardConversion(target.ReturnType, to, value, check, site);
    }
}
