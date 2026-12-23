using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

namespace SynmerScript;

partial class FunctionEmitter
{
    string Value(IOperation op)
    {
        var type = op.Type;
        if (type == null && op.ConstantValue is { HasValue: true, Value: null }) return I32(0);
        if (type == null) throw Error(op.Syntax, $"Expected a value, got '{op.Kind}'.");
        type = Closed(type);
        if (type.SpecialType != System_Void) compiler.RequireType(type, op.Syntax, allowView: true);
        if (op.ConstantValue.HasValue)
            return Constants.Check(compiler, op, binding, executable: true)
                ? Constant(Scalar(type), op.ConstantValue.Value) : "(unreachable)";

        string value = op switch
        {
            IInstanceReferenceOperation instance when type.IsReferenceType => Receiver(instance),
            IPropertyReferenceOperation { Property.Name: "Length" } p when compiler.IsView(p.Instance?.Type) =>
                $"(i32.load offset=4 {Value(p.Instance!)})",
            IPropertyReferenceOperation { Property.IsIndexer: false } p => PropertyGet(p),
            _ when IsLocation(op) => Read(Location(op)),
            IDefaultValueOperation => Default(type),
            ITypeParameterObjectCreationOperation parameter => Create(parameter, parameter.Initializer),
            IObjectCreationOperation creation => Create(creation, creation.Initializer),
            IInvocationOperation call => Invoke(call),
            IConversionOperation conversion => Convert(conversion),
            IIsTypeOperation test => IsInstance(test.ValueOperand, test.TypeOperand),
            IIsPatternOperation { Pattern: IDeclarationPatternOperation
                { MatchedType: { } match, DeclaredSymbol: ILocalSymbol local } } test =>
                IsInstance(test.Value, match, local),
            IUnaryOperation unary => Unary(unary, Value(unary.Operand)),
            IBinaryOperation binary => EvaluateBinary(binary),
            IConditionalOperation { IsRef: false } cond =>
                $"(if (result {Representation(type)}) {Value(cond.Condition)} (then {Value(cond.WhenTrue)}) (else {Value(cond.WhenFalse!)}))",
            ISimpleAssignmentOperation { IsRef: false } assign => Assign(op, assign.Target, assign.Value),
            ICompoundAssignmentOperation compound => Assign(op, compound.Target, compound.Value),
            IIncrementOrDecrementOperation inc => Assign(op, inc.Target, null),
            _ => throw Error(op.Syntax, $"Unsupported expression '{op.Kind}'.")
        };
        // Earlier operands and receivers may be needed across an allocating call in a later operand.
        return type.IsReferenceType && op is not (IObjectCreationOperation or IConversionOperation { Conversion.IsReference: true })
            ? Protect(type, value) : value;
    }

    string Default(ITypeSymbol type)
    {
        if (!Aggregate(type)) return Constant(Scalar(type), null);
        var slot = Allocate(type);
        return Block("i32", $"(memory.fill {slot.Place} (i32.const 0) {I32(Size(type))}) {slot.Place}");
    }

    string Convert(IConversionOperation op)
    {
        if (op.Conversion.IsIdentity) return Value(op.Operand);
        if (op.Operand is IDefaultValueOperation && (op.Operand.Type == null ||
            SymbolEqualityComparer.Default.Equals(op.Type, op.Operand.Type))) return Default(Closed(op.Type!));
        if (compiler.IsView(op.Type)) return View(op);
        if (op.OperatorMethod != null || op.Operand.Type == null)
            throw Error(op.Syntax, $"Unsupported conversion to '{op.Type}'.");
        if ((op.Conversion.IsReference || op.Operand.Type is ITypeParameterSymbol || op.Type is ITypeParameterSymbol) &&
            Closed(op.Type!) is INamedTypeSymbol { IsReferenceType: true } target && Closed(op.Operand.Type).IsReferenceType)
        {
            var value = Value(op.Operand);
            if (op.Conversion.IsImplicit) return value;
            var temp = Temp("i32");
            var reference = Get(temp);
            string match = $"(call {module.Runtime("ss_is")} {reference} {module.TypeId(target)})";
            string cast = op.IsTryCast
                ? $"(select {reference} {I32(0)} {match})"
                : $"(if {reference} (then (if (i32.eqz {match}) (then unreachable)))) {reference}";
            return Block("i32", $"(local.set {temp} {value}) {cast}");
        }
        return ConvertValue(Scalar(Closed(op.Operand.Type)), Scalar(Closed(op.Type!)), Value(op.Operand), op.IsChecked, op.Syntax);
    }

    string IsInstance(IOperation operand, ITypeSymbol target, ILocalSymbol? local = null)
    {
        if (Closed(target) is not INamedTypeSymbol { IsReferenceType: true } type ||
            !compiler.Layouts.Types.ContainsKey(type) || operand.Type != null && Closed(operand.Type).IsValueType)
            throw Error(operand.Syntax, "Type tests require script classes or interfaces.");
        var value = Value(operand);
        if (local == null) return $"(call {module.Runtime("ss_is")} {value} {module.TypeId(type)})";
        var temp = Temp("i32");
        var match = $"(call {module.Runtime("ss_is")} {Get(temp)} {module.TypeId(type)})";
        var bind = Declare(local, operand.Syntax, Get(temp));
        return Block("i32", $"(local.set {temp} {value}) (if (result i32) {match} (then {bind} {I32(1)}) (else {I32(0)}))");
    }

    string EvaluateBinary(IBinaryOperation op)
    {
        var left = op.LeftOperand;
        var right = op.RightOperand;
        if (op.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals &&
            (left.Type?.IsReferenceType == true || right.Type?.IsReferenceType == true))
        {
            // Roslyn may insert implicit object conversions for built-in reference equality.
            string ReferenceOperand(IOperation value)
            {
                if (value is IConversionOperation { IsImplicit: true, Type.SpecialType: System_Object } conversion)
                    value = conversion.Operand;
                if (value.Type != null && Closed(value.Type) is { IsValueType: true } type)
                    throw Error(op.Syntax, $"Reference equality would require boxing '{type}'.");
                return Value(value);
            }

            var code = op.OperatorKind == BinaryOperatorKind.Equals ? "eq" : "ne";
            return $"(i32.{code} {ReferenceOperand(left)} {ReferenceOperand(right)})";
        }
        var a = Value(left);
        var b = Value(right);
        return op.OperatorKind switch
        {
            BinaryOperatorKind.ConditionalAnd => $"(if (result i32) {a} (then {b}) (else (i32.const 0)))",
            BinaryOperatorKind.ConditionalOr => $"(if (result i32) {a} (then (i32.const 1)) (else {b}))",
            _ => Binary(op, a, b)
        };
    }
}
