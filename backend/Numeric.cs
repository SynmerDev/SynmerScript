using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

namespace SynmerScript;

internal sealed partial class FunctionEmitter
{
    static string Constant(SpecialType type, object? value)
    {
        var literal = value switch
        {
            null => "0",
            bool b => b ? "1" : "0",
            float f => FloatLiteral(f),
            double d => FloatLiteral(d),
            _ => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture)
        };
        return $"({Wasm(type)}.const {literal})";
    }

    static string FloatLiteral(double value) => value switch
    {
        double.PositiveInfinity => "inf",
        double.NegativeInfinity => "-inf",
        double.NaN => "nan",
        _ => value.ToString("R", CultureInfo.InvariantCulture)
    };

    static bool Floating(SpecialType type) => type is System_Single or System_Double;
    internal static bool Narrow(SpecialType type) => type is System_SByte or System_Byte or System_Int16 or System_UInt16;
    static string Sign(SpecialType type) => type is System_SByte or System_Int16 or System_Int32 or System_Int64 ? "_s" : "_u";

    internal static (long Min, ulong Max) Bounds(SpecialType type) => type switch
    {
        System_Boolean => (0, 1),
        System_SByte => (sbyte.MinValue, (ulong)sbyte.MaxValue),
        System_Byte => (0, byte.MaxValue),
        System_Int16 => (short.MinValue, (ulong)short.MaxValue),
        System_UInt16 => (0, ushort.MaxValue),
        System_Int32 => (int.MinValue, int.MaxValue),
        System_UInt32 => (0, uint.MaxValue),
        System_Int64 => (long.MinValue, long.MaxValue),
        System_UInt64 => (0, ulong.MaxValue),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    string ConvertValue(SpecialType from, SpecialType to, string value, bool isChecked, SyntaxNode site)
    {
        if (from == None || to == None)
            throw Error(site, "Unsupported scalar conversion");
        if (from == to)
            return value;
        var source = Wasm(from);
        var target = Wasm(to);
        if (Floating(to))
        {
            if (!Floating(from))
                return $"({target}.convert_{source}{Sign(from)} {value})";
            return to == System_Single ? $"(f32.demote_f64 {value})" : $"(f64.promote_f32 {value})";
        }
        if (Floating(from))
        {
            if (!isChecked)
                throw Error(site, "Floating-point to integer conversions require checked");
            var truncated = $"({target}.trunc_{source}{Sign(to)} {value})";
            if (!Narrow(to))
                return truncated;
            value = truncated;
            from = Sign(to) == "_s" ? System_Int32 : System_UInt32;
            source = "i32";
        }

        // Test the original value before wrap or sign extension loses information.
        var (min, max) = Bounds(from);
        var (lower, upper) = Bounds(to);
        var guard = "";
        if (isChecked && (min < lower || max > upper))
        {
            var temp = Temp(source);
            guard = $"(local.set {temp} {value})";
            value = Get(temp);
            if (min < lower)
                guard += $" (if ({source}.lt_s {value} {Constant(from, lower)}) (then unreachable))";
            if (max > upper)
                guard += $" (if ({source}.gt{Sign(from)} {value} {Constant(from, upper)}) (then unreachable))";
        }

        if (source != target)
            value = source == "i32" ? $"(i64.extend_i32{Sign(from)} {value})" : $"(i32.wrap_i64 {value})";
        if (!isChecked && Narrow(to) && (min < lower || max > upper))
        {
            value = lower == 0 ? $"(i32.and {value} (i32.const {upper}))"
                : $"(i32.extend{(to == System_SByte ? 8 : 16)}_s {value})";
        }
        return guard.Length == 0 ? value : Block(target, $"{guard} {value}");
    }

    string Unary(IUnaryOperation op, string value)
    {
        if (op.OperatorMethod != null)
            throw Error(op.Syntax, "User-defined unary operators are unsupported");
        var type = Scalar(Closed(op.Type!));
        var wasm = Wasm(type);
        switch (op.OperatorKind)
        {
            case UnaryOperatorKind.Plus:
                return value;
            case UnaryOperatorKind.Not:
                return $"(i32.eqz {value})";
            case UnaryOperatorKind.BitwiseNegation:
                var flipped = $"({wasm}.xor {value} ({wasm}.const -1))";
                return Narrow(type) ? ConvertValue(System_Int32, type, flipped, false, op.Syntax) : flipped;
            case UnaryOperatorKind.Minus:
                if (Floating(type))
                    return $"({wasm}.neg {value})";
                return Operation(BinaryOperatorKind.Subtract, type, Constant(type, 0), value, op.IsChecked, op.Syntax);
            default:
                throw Error(op.Syntax, $"Unsupported unary operator {op.OperatorKind}");
        }
    }

    string Binary(IBinaryOperation op, string left, string right)
    {
        if (op.OperatorMethod != null)
            throw Error(op.Syntax, "User-defined binary operators are unsupported");
        var type = Scalar(Closed(op.LeftOperand.Type!));
        // Comparisons of narrow enums return a bool. Arithmetic on those same
        // enums implicitly converts the result back to the underlying width.
        if (Narrow(type) && op.Type!.SpecialType == System_Boolean)
            type = System_Int32;
        return Operation(op.OperatorKind, type, left, right, op.IsChecked, op.Syntax);
    }

    string Increment(IIncrementOrDecrementOperation op, string value)
    {
        if (op.OperatorMethod != null)
            throw Error(op.Syntax, "User-defined increment and decrement are unsupported");
        var target = Scalar(Closed(op.Target.Type!));
        var kind = op.Kind == OperationKind.Increment ? BinaryOperatorKind.Add : BinaryOperatorKind.Subtract;
        return Operation(kind, target, value, Constant(target, 1), op.IsChecked, op.Syntax);
    }

    string Compound(ICompoundAssignmentOperation op, string left, string right)
    {
        if (op.OperatorMethod != null)
            throw Error(op.Syntax, "User-defined compound operators are unsupported");
        var target = Scalar(Closed(op.Target.Type!));
        var checkResult = op.IsChecked;
        // IsChecked describes the shift itself. Its implicit narrowing on writeback
        // still observes the enclosing checked/unchecked context.
        if (Narrow(target) && op.OperatorKind is BinaryOperatorKind.LeftShift or BinaryOperatorKind.UnsignedRightShift)
        {
            var context = op.Syntax.Ancestors().FirstOrDefault(n => n is CheckedExpressionSyntax or CheckedStatementSyntax);
            checkResult = context?.Kind() is SyntaxKind.CheckedExpression or SyntaxKind.CheckedStatement;
        }
        return Operation(op.OperatorKind, target, left, right, checkResult, op.Syntax);
    }

    string Operation(BinaryOperatorKind kind, SpecialType type, string left, string right, bool isChecked, SyntaxNode site)
    {
        var wasm = Wasm(type);
        var floating = Floating(type);
        var suffix = floating ? "" : Sign(Narrow(type) ? System_Int32 : type);
        var code = kind switch
        {
            BinaryOperatorKind.Add => "add",
            BinaryOperatorKind.Subtract => "sub",
            BinaryOperatorKind.Multiply => "mul",
            BinaryOperatorKind.Divide => "div" + suffix,
            BinaryOperatorKind.Remainder when !floating => "rem" + suffix,
            BinaryOperatorKind.And => "and",
            BinaryOperatorKind.Or => "or",
            BinaryOperatorKind.ExclusiveOr => "xor",
            BinaryOperatorKind.LeftShift => "shl",
            BinaryOperatorKind.RightShift => "shr" + suffix,
            BinaryOperatorKind.UnsignedRightShift => "shr_u",
            BinaryOperatorKind.Equals => "eq",
            BinaryOperatorKind.NotEquals => "ne",
            BinaryOperatorKind.LessThan => "lt" + suffix,
            BinaryOperatorKind.LessThanOrEqual => "le" + suffix,
            BinaryOperatorKind.GreaterThan => "gt" + suffix,
            BinaryOperatorKind.GreaterThanOrEqual => "ge" + suffix,
            _ => throw Error(site, $"Unsupported {type} operator {kind}")
        };
        if (wasm == "i64" && kind is BinaryOperatorKind.LeftShift or BinaryOperatorKind.RightShift or BinaryOperatorKind.UnsignedRightShift)
            right = $"(i64.extend_i32_u {right})";

        if (isChecked && !floating && code is "add" or "sub" or "mul")
        {
            if (wasm == "i64")
                return CheckedLong(code, suffix, left, right);
            var wide = suffix == "_s" ? System_Int64 : System_UInt64;
            var expression = $"(i64.{code} (i64.extend_i32{suffix} {left}) (i64.extend_i32{suffix} {right}))";
            return ConvertValue(wide, type, expression, true, site);
        }

        if (code == "rem_s" && !Narrow(type))
        {
            // Wasm rem_s returns zero for min % -1; the script ABI requires a trap.
            var lhs = Temp(wasm);
            var rhs = Temp(wasm);
            return Block(wasm, $"""
                (local.set {lhs} {left}) (local.set {rhs} {right})
                (if (i32.and ({wasm}.eq {Get(lhs)} {Constant(type, Bounds(type).Min)})
                             ({wasm}.eq {Get(rhs)} ({wasm}.const -1))) (then unreachable))
                ({wasm}.rem_s {Get(lhs)} {Get(rhs)})
                """);
        }
        var value = $"({wasm}.{code} {left} {right})";
        return Narrow(type) ? ConvertValue(System_Int32, type, value, isChecked, site) : value;
    }

    string CheckedLong(string code, string suffix, string left, string right)
    {
        var lhs = Temp("i64");
        var rhs = Temp("i64");
        var result = Temp("i64");
        var a = Get(lhs);
        var b = Get(rhs);
        var r = Get(result);
        // Signed add/sub overflow changes the result sign relative to the left
        // operand for equal/opposite input signs respectively. Multiplication
        // must round-trip through division when the first operand is nonzero.
        var overflow = (code, suffix) switch
        {
            ("add", "_u") => $"(i64.lt_u {r} {a})",
            ("sub", "_u") => $"(i64.lt_u {a} {b})",
            ("add", _) => $"(i64.lt_s (i64.and (i64.xor {a} {r}) (i64.xor {b} {r})) (i64.const 0))",
            ("sub", _) => $"(i64.lt_s (i64.and (i64.xor {a} {r}) (i64.xor {a} {b})) (i64.const 0))",
            _ => $"(if (result i32) (i64.eqz {a}) (then (i32.const 0)) (else (i64.ne (i64.div{suffix} {r} {a}) {b})))"
        };
        return Block("i64", $"""
            (local.set {lhs} {left}) (local.set {rhs} {right})
            (local.set {result} (i64.{code} {a} {b}))
            (if {overflow} (then unreachable)) {r}
            """);
    }
}
