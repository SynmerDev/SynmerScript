using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace SynmerScript;

partial class FunctionEmitter
{
    string IsPattern(IOperation input, IOperation pattern)
    {
        if (input.Type == null) return I32(0); // An untyped null in a simple type test.
        var type = Closed(input.Type);
        var key = Temp(Representation(type));
        var value = Value(input);
        var match = Match(type, Get(key), pattern);
        return Block("i32", $"(local.set {key} {value}) {match}");
    }

    string Match(ITypeSymbol input, string key, IOperation pattern, IOperation? guard = null)
    {
        string Test(IPatternOperation part) => Match(input, key, part);
        string match;
        switch (pattern)
        {
            case IDiscardPatternOperation:
                match = I32(1);
                break;
            case IConstantPatternOperation constant:
                match = MatchConstant(input, key, constant.Value);
                break;
            case IRelationalPatternOperation relation:
                match = MatchConstant(input, key, relation.Value, relation.OperatorKind);
                break;
            case INegatedPatternOperation negated:
                match = $"(i32.eqz {Test(negated.Pattern)})";
                break;
            case IBinaryPatternOperation binary:
                var left = Test(binary.LeftPattern);
                var right = Test(binary.RightPattern);
                match = binary.OperatorKind == BinaryOperatorKind.And
                    ? $"(if (result i32) {left} (then {right}) (else {I32(0)}))"
                    : $"(if (result i32) {left} (then {I32(1)}) (else {right}))";
                break;
            case IIsTypeOperation test:
                match = MatchType(input, key, test.TypeOperand, pattern.Syntax);
                break;
            case ITypePatternOperation type:
                match = MatchType(input, key, type.MatchedType, pattern.Syntax);
                break;
            case IDeclarationPatternOperation declaration:
                match = MatchType(input, key, declaration.MatchedType, pattern.Syntax, declaration.DeclaredSymbol as ILocalSymbol);
                break;
            case IRecursivePatternOperation { DeconstructSymbol: null, DeconstructionSubpatterns.IsEmpty: true,
                PropertySubpatterns.IsEmpty: true } empty:
                match = MatchType(input, key, empty.MatchedType, pattern.Syntax, empty.DeclaredSymbol as ILocalSymbol);
                break;
            default:
                throw Error(pattern.Syntax, $"Unsupported pattern '{pattern.Kind}'.");
        }
        return guard == null ? match : $"(if (result i32) {match} (then {Value(guard)}) (else {I32(0)}))";
    }

    string MatchType(ITypeSymbol input, string key, ITypeSymbol? target, SyntaxNode site, ILocalSymbol? local = null)
    {
        if (target == null && local == null) return I32(1);

        // After "and", a var local can have a narrower type than the captured input.
        Slot? variable = local == null ? null : variables[local];
        var type = variable?.Type ?? Closed(target!);
        // A static contract may have only reference metadata, with no Wasm type ID.
        if (input.IsValueType && type.TypeKind == TypeKind.Interface && compiler.IsScriptSymbol(type))
        {
            bool implements = input.AllInterfaces.Contains(type, SymbolEqualityComparer.Default);
            if (implements && variable != null) throw Error(site, "Struct boxing is unsupported.");
            return I32(implements ? 1 : 0);
        }
        // Value already validated the input, including Span and ReadOnlySpan.
        bool sameType = SymbolEqualityComparer.Default.Equals(input, type);
        if (variable == null && !sameType) compiler.RequireType(type, site);
        compiler.CheckDelegateVariance(input, type, site);
        var match = I32(1);
        if (input.IsReferenceType && type.IsReferenceType)
        {
            // A var pattern also binds a null reference.
            if (target != null)
                match = sameType
                    ? $"(i32.ne {key} {I32(0)})"
                    : $"(call {module.Runtime("ss_is")} {key} {module.TypeId((INamedTypeSymbol)type)})";
        }
        else if (!sameType) return I32(0);

        if (variable is not { } slot) return match;
        var bind = Store(slot, key);
        return $"(if (result i32) {match} (then {bind} {I32(1)}) (else {I32(0)}))";
    }

    string MatchConstant(ITypeSymbol input, string key, IOperation constant, BinaryOperatorKind comparison = BinaryOperatorKind.Equals)
    {
        Constants.Check(compiler, constant, binding);
        var operand = constant.Type == null ? null : Closed(constant.Type);
        if (operand != null) compiler.RequireType(operand, constant.Syntax);
        var value = constant.ConstantValue.Value;
        if (value == null) return input.IsReferenceType ? $"(i32.eqz {key})" : I32(0);
        if (!SymbolEqualityComparer.Default.Equals(input, operand)) return I32(0);
        var type = Scalar(input);
        // Constant patterns use floating-point Equals semantics, including NaN matching itself.
        if (value is float.NaN or double.NaN) return $"({Wasm(type)}.ne {key} {key})";
        return Operation(comparison, type, key, Constant(type, value), false, constant.Syntax);
    }

    string SwitchExpression(ISwitchExpressionOperation selection, Slot? destination)
    {
        var input = Closed(selection.Value.Type!);
        var key = Temp(Representation(input));
        var wasm = Representation(Closed(selection.Type!));
        var result = destination == null ? Temp(wasm) : "";
        var exit = "$match" + locals.Count;
        var code = new StringBuilder($"(block {exit} (local.set {key} {Value(selection.Value)})");
        foreach (var arm in selection.Arms)
        {
            code.Append(EnterLocals(arm.Locals));
            var test = Match(input, Get(key), arm.Pattern, arm.Guard);
            var value = Value(arm.Value, destination);
            var write = destination == null ? $"(local.set {result} {value})" : value;
            var cleanup = ClearLocals(arm.Locals);
            code.AppendLine($"(if {test} (then {write} {cleanup} (br {exit}))) {cleanup}");
        }
        // Non-exhaustive C# switch expressions fail when none of the arms match.
        code.Append("unreachable)");
        return destination == null ? Block(wasm, $"{code} {Get(result)}") : code.ToString();
    }
}
