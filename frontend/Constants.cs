using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace SynmerScript;

internal static class Constants
{
    // Folding skips normal expression lowering. Check the operands here, but
    // check named constants' initializers once at their declaration.
    public static bool Check(Compiler compiler, IOperation value, bool executable = false)
    {
        bool canFold = true;
        foreach (var op in value.DescendantsAndSelf())
        {
            // Roslyn inserts object conversions for built-in reference equality.
            // The underlying reference or null literal is visited separately.
            if (op is IConversionOperation
                {
                    IsImplicit: true, Type.SpecialType: SpecialType.System_Object,
                    Parent: IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals }
                } conversion && conversion.Operand.Type?.IsValueType != true)
                continue;

            if (op != value && op.Type is { } type)
                compiler.RequireType(type, op.Syntax);

            switch (op)
            {
                case IFieldReferenceOperation field:
                    var owner = field.Field.ContainingType;
                    if (Compiler.Scalar(owner) == SpecialType.None && !compiler.Layouts.Types.ContainsKey(owner))
                        throw Compiler.Error(op.Syntax, $"Unsupported constant '{field.Field}'.");
                    break;
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.Remainder,
                    Type.SpecialType: SpecialType.System_Single or SpecialType.System_Double }:
                    throw Compiler.Error(op.Syntax, "Floating-point remainder is unsupported.");
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder,
                    LeftOperand.ConstantValue: { HasValue: true, Value: int.MinValue or long.MinValue },
                    RightOperand.ConstantValue: { HasValue: true, Value: -1 or -1L } }:
                    // Roslyn folds these constants, but the script ABI traps even in unchecked code.
                    if (Skipped(op, value)) break;
                    if (!executable) throw Compiler.Error(op.Syntax, "This division or remainder would trap in a constant initializer.");
                    canFold = false;
                    break;
                case ILiteralOperation or ILocalReferenceOperation or IDefaultValueOperation or IObjectCreationOperation
                    or IConversionOperation or IUnaryOperation or IBinaryOperation or IConditionalOperation:
                    break;
                default:
                    throw Compiler.Error(op.Syntax, $"Unsupported constant expression '{op.Kind}'.");
            }
        }
        return canFold;
    }

    static bool Skipped(IOperation child, IOperation root)
    {
        for (; child != root; child = child.Parent!)
        {
            if (child.Parent is IConditionalOperation c && c.Condition.ConstantValue is { HasValue: true, Value: bool test } &&
                child == (test ? c.WhenFalse : c.WhenTrue)) return true;
            if (child.Parent is IBinaryOperation b && child == b.RightOperand &&
                (b.OperatorKind == BinaryOperatorKind.ConditionalAnd && b.LeftOperand.ConstantValue is { HasValue: true, Value: false } ||
                 b.OperatorKind == BinaryOperatorKind.ConditionalOr && b.LeftOperand.ConstantValue is { HasValue: true, Value: true })) return true;
        }
        return false;
    }
}
