using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

namespace SynmerScript;

partial class FunctionEmitter
{
    string? conditionalReceiver;

    // With a destination, emit a statement that writes an independent aggregate slot.
    // Without one, emit an expression whose result can outlive evaluation of later operands.
    string Value(IOperation op, Slot? destination = null)
    {
        if (op is IConditionalAccessInstanceOperation) return conditionalReceiver!;
        var type = op.Type;
        if (type == null && op.ConstantValue is { HasValue: true, Value: null }) return I32(0);
        if (type == null) throw Error(op.Syntax, $"Expected a value, got '{op.Kind}'.");
        type = Closed(type);
        if (type.SpecialType != System_Void) compiler.RequireType(type, op.Syntax, allowView: true);
        if (op.ConstantValue.HasValue)
            return Constants.Check(compiler, op, binding, executable: true)
                ? Constant(Scalar(type), op.ConstantValue.Value) : "(unreachable)";
        if (op is IConditionalAccessOperation access) return ConditionalAccess(access, type);

        // Updates and short-circuit expressions produce a value in their own storage.
        string CopyResult(string result) => destination is { } target ? Store(target, result) : result;

        var place = destination?.Place;
        string value = op switch
        {
            IInstanceReferenceOperation instance when type.IsReferenceType => Receiver(instance),
            IPropertyReferenceOperation { Property.Name: "Length" } p when compiler.IsView(p.Instance?.Type) =>
                $"(i32.load offset=4 {Value(p.Instance!)})",
            _ when IsLocation(op) => destination is { } slot ? Store(slot, Location(op).Place) : Read(Location(op)),
            IPropertyReferenceOperation p => PropertyGet(p, place),
            IDefaultValueOperation => Default(type, place),
            ITupleOperation pair => FloatPair(pair, place),
            IDeconstructionAssignmentOperation split => DeconstructPair(split, place),
            ITypeParameterObjectCreationOperation parameter => Create(parameter, parameter.Initializer, place),
            IObjectCreationOperation creation => Create(creation, creation.Initializer, place),
            IWithOperation copy => With(copy, place),
            IInvocationOperation call => Invoke(call, place),
            IDelegateCreationOperation creation => CreateDelegate(creation, (INamedTypeSymbol)type),
            IEventAssignmentOperation assignment => EventAssignment(assignment),
            IConversionOperation conversion => Convert(conversion, destination),
            IIsTypeOperation test => IsPattern(test.ValueOperand, test),
            IIsPatternOperation test => IsPattern(test.Value, test.Pattern),
            ISwitchExpressionOperation selection => SwitchExpression(selection, destination),
            ICoalesceOperation coalesce => Coalesce(coalesce, type, destination),
            IUnaryOperation { OperatorMethod: { } method } unary =>
                Operator(binding.Method(method, unary.ConstrainedToType), unary.Syntax, unary.Operand, destination: place),
            IUnaryOperation unary => Unary(unary, Value(unary.Operand)),
            IBinaryOperation { OperatorMethod: { } method,
                OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } binary =>
                CopyResult(ConditionalOperator(binary, method)),
            IBinaryOperation { OperatorMethod: { } method } binary =>
                Operator(binding.Method(method, binary.ConstrainedToType), binary.Syntax, binary.LeftOperand, binary.RightOperand, place),
            IBinaryOperation binary => EvaluateBinary(binary),
            IConditionalOperation { IsRef: false } cond =>
                $"(if {(destination == null ? $"(result {Representation(type)})" : "")} {Value(cond.Condition)} " +
                $"(then {Value(cond.WhenTrue, destination)}) (else {Value(cond.WhenFalse!, destination)}))",
            ISimpleAssignmentOperation { IsRef: false } assign => CopyResult(Assign(op, assign.Target, assign.Value)),
            ICoalesceAssignmentOperation { Target.Type: ITypeParameterSymbol } assign when type.IsValueType =>
                Value(assign.Target, destination),
            ICoalesceAssignmentOperation assign when type.IsReferenceType => Assign(op, assign.Target, assign.Value),
            ICompoundAssignmentOperation compound => CopyResult(Assign(op, compound.Target, compound.Value)),
            IIncrementOrDecrementOperation inc => CopyResult(Assign(op, inc.Target, null)),
            _ => throw Error(op.Syntax, $"Unsupported expression '{op.Kind}'.")
        };
        // Earlier operands and receivers may be needed across an allocating call in a later operand.
        return type.IsReferenceType && op is not (IObjectCreationOperation or IConversionOperation { Conversion.IsReference: true })
            ? Protect(type, value) : value;
    }

    string Zero(ITypeSymbol type, string place) => $"(memory.fill {place} (i32.const 0) {I32(Size(type))})";

    string FloatPair(ITupleOperation pair, string? destination)
    {
        string address = destination ?? Allocate(Closed(pair.Type!)).Place;
        string first = Value(pair.Elements[0]);
        string second = Value(pair.Elements[1]);
        string store = $"(f32.store {address} {first}) (f32.store offset=4 {address} {second})";
        return destination == null ? Block("i32", $"{store} {address}") : $"(block {store})";
    }

    string DeconstructPair(IDeconstructionAssignmentOperation split, string? destination)
    {
        static IOperation Unwrap(IOperation op) => op is IDeclarationExpressionOperation declaration
            ? declaration.Expression : op;

        if (Unwrap(split.Target) is not ITupleOperation tuple || !Compiler.FloatPair(Closed(split.Value.Type!)))
            throw Error(split.Syntax, "Expected a pair of floats.");
        // The RHS snapshot must survive assignments to either of its original elements.
        string pair = Temp("i32");
        string code = $"(local.set {pair} {Value(split.Value)})";
        for (int i = 0; i < 2; ++i)
        {
            var target = Unwrap(tuple.Elements[i]);
            if (target is IDiscardOperation) continue;
            if (target is not (ILocalReferenceOperation or IParameterReferenceOperation))
                throw Error(target.Syntax, "Float pair deconstruction requires locals, parameters or discards.");
            code += Store(Location(target), $"(f32.load offset={4 * i} {Get(pair)})");
        }
        return destination == null ? Block("i32", $"{code} {Get(pair)}")
            : $"(block {code} (memory.copy {destination} {Get(pair)} (i32.const 8)))";
    }

    string Default(ITypeSymbol type, string? destination = null)
    {
        if (destination != null) return Zero(type, destination);
        if (!Aggregate(type)) return Constant(Scalar(type), null);
        var slot = Allocate(type);
        return Block("i32", $"{Zero(type, slot.Place)} {slot.Place}");
    }

    string Convert(IConversionOperation op, Slot? destination)
    {
        if (op.Operand is IDefaultValueOperation { Type: null }) return Default(Closed(op.Type!), destination?.Place);
        if (compiler.IsView(op.Type)) return View(op, destination);
        // Overload selection belongs to the open body, storage to the closed one.
        // A user conversion must run even if specialization unifies both types.
        if (op.OperatorMethod is { } method)
            return Operator(binding.Method(method, op.ConstrainedToType), op.Syntax, op.Operand, destination: destination?.Place);
        if (op.Operand.Type == null)
            throw Error(op.Syntax, $"Unsupported conversion to '{op.Type}'.");
        var from = Closed(op.Operand.Type);
        var to = Closed(op.Type!);
        if (destination != null && SymbolEqualityComparer.Default.Equals(from, to))
            return Value(op.Operand, destination);
        return StandardConversion(from, to, Value(op.Operand), op.IsChecked, op.Syntax, op);
    }

    string StandardConversion(ITypeSymbol from, ITypeSymbol to, string value, bool check, SyntaxNode site,
        IConversionOperation? bound = null)
    {
        if (SymbolEqualityComparer.Default.Equals(from, to)) return value;
        compiler.CheckStandardConversion(from, to, site);
        if (from.IsReferenceType && to.IsReferenceType)
        {
            var implicitCast = bound?.Conversion.IsImplicit ?? compiler.Compilation.ClassifyConversion(from, to).IsImplicit;
            return implicitCast ? value : ReferenceCast((INamedTypeSymbol)to, value, bound?.IsTryCast == true);
        }
        return ConvertValue(Scalar(from), Scalar(to), value, check, site);
    }

    string ReferenceCast(INamedTypeSymbol target, string value, bool tryCast)
    {
        var temp = Temp("i32");
        var reference = Get(temp);
        string match = $"(call {module.Runtime("ss_is")} {reference} {module.TypeId(target)})";
        string cast = tryCast
            ? $"(select {reference} {I32(0)} {match})"
            : $"(if {reference} (then (if (i32.eqz {match}) (then unreachable)))) {reference}";
        return Block("i32", $"(local.set {temp} {value}) {cast}");
    }

    string ConditionalAccess(IConditionalAccessOperation op, ITypeSymbol type)
    {
        if (!Closed(op.Operation.Type!).IsReferenceType)
            throw Error(op.Syntax, "Conditional access requires a reference receiver.");

        // Value roots the receiver and any reference result through the enclosing expression.
        // A nested access can use the outer receiver while computing its own.
        var receiver = Value(op.Operation);
        var temp = Temp("i32");
        var outer = conditionalReceiver;
        conditionalReceiver = Get(temp);
        var present = Value(op.WhenNotNull);
        conditionalReceiver = outer;
        var test = $"(local.tee {temp} {receiver})";
        return type.SpecialType == System_Void
            ? $"(if {test} (then {present}))"
            : $"(if (result i32) {test} (then {present}) (else {I32(0)}))";
    }

    string Coalesce(string left, string right)
    {
        var temp = Temp("i32");
        return $"(if (result i32) (local.tee {temp} {left}) (then {Get(temp)}) (else {right}))";
    }

    string Coalesce(ICoalesceOperation op, ITypeSymbol type, Slot? destination)
    {
        if (op.Value.Type == null) return Value(op.WhenNull, destination);
        var source = Closed(op.Value.Type);
        if (op.ValueConversion.MethodSymbol == null)
        {
            compiler.CheckStandardConversion(source, type, op.Syntax);
            return source.IsValueType ? Value(op.Value, destination) : Coalesce(Value(op.Value), Value(op.WhenNull));
        }
        var left = Value(op.Value);
        // An unconstrained T can specialize to a value type. Even zero must go through the conversion.
        var temp = source.IsValueType ? null : Temp("i32");
        var result = Converted(op.ValueConversion, source, type, temp == null ? left : Get(temp), false, op.Syntax);
        if (temp != null)
            result = $"(if (result {Representation(type)}) (local.tee {temp} {left}) (then {result}) (else {Value(op.WhenNull)}))";
        return destination is { } slot ? Store(slot, result) : result;
    }

    string EvaluateBinary(IBinaryOperation op)
    {
        var left = op.LeftOperand;
        var right = op.RightOperand;
        if (left.Type?.TypeKind == TypeKind.Delegate || right.Type?.TypeKind == TypeKind.Delegate)
            return DelegateOperation(op.OperatorKind, Value(left), Value(right));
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
