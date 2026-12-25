using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace SynmerScript;

internal static class Constants
{
    // Folding skips normal expression lowering. Check the operands here, but
    // check named constants' initializers once at their declaration.
    public static bool Check(Compiler compiler, IOperation value, Substitution? binding = null, bool executable = false)
    {
        ITypeSymbol Closed(ITypeSymbol type) => binding?.Type(type) ?? type;

        void CheckType(ITypeSymbol type, SyntaxNode site, IFieldSymbol? constant = null)
        {
            // Declaration constants are checked before their type arguments are bound.
            // Only closed uses have layouts, including for framework delegates.
            if (binding == null && type is INamedTypeSymbol named &&
                (named.IsGenericType && compiler.IsScriptSymbol(named) || compiler.FrameworkDelegate(named)))
            {
                foreach (var argument in named.TypeArguments)
                    if (argument is not ITypeParameterSymbol) CheckType(argument, site);
                return;
            }

            type = Closed(type);
            if (constant == null) compiler.RequireType(type, site);
            else if (Compiler.Scalar(type) == SpecialType.None && !compiler.Layouts.Types.ContainsKey((INamedTypeSymbol)type)
                && !SymbolEqualityComparer.Default.Equals(type, compiler.MathF))
                throw Compiler.Error(site, $"Unsupported constant '{constant}'.");
        }

        bool canFold = true;
        foreach (var op in value.DescendantsAndSelf())
        {
            // Roslyn inserts object conversions for built-in reference equality.
            // The underlying reference or null literal is visited separately.
            if (op is IConversionOperation
                {
                    IsImplicit: true, Type.SpecialType: SpecialType.System_Object,
                    Parent: IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals }
                } conversion && (conversion.Operand.Type == null || !Closed(conversion.Operand.Type).IsValueType))
                continue;

            if (op != value && op.Type is { } type && !(op is IDefaultValueOperation && type is ITypeParameterSymbol))
                CheckType(type, op.Syntax);

            switch (op)
            {
                case IConversionOperation { Operand.Type: { } from, Type: { } to }:
                    compiler.CheckDelegateVariance(Closed(from), Closed(to), op.Syntax);
                    break;
                case ISizeOfOperation size when Compiler.Scalar(size.TypeOperand) != SpecialType.None:
                    break;
                case IFieldReferenceOperation field:
                    CheckType(field.Field.ContainingType, op.Syntax, field.Field);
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
