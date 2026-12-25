using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace SynmerScript;

partial class WasmModule
{
    readonly Dictionary<string, IMethodSymbol> mathImports = [];

    // Roslyn binds overloads against System.Runtime. The code also identifies
    // distinct adapters for Round(float, int) and Round(float, MidpointRounding).
    public string? MathCode(IMethodSymbol method, SyntaxNode site) =>
        !SymbolEqualityComparer.Default.Equals(method.ContainingType, Compiler.MathF) ? null : method.Name switch
    {
        "Sqrt" => "f32.sqrt", "Abs" => "f32.abs", "Floor" => "f32.floor", "Ceiling" => "f32.ceil",
        "Truncate" => "f32.trunc", "CopySign" => "f32.copysign", "Max" => "f32.max", "Min" => "f32.min",
        "Round" when method.Parameters.Length == 1 => "f32.nearest",
        "Round" when method.Parameters.Length == 3 => "round_digits_mode",
        "Round" => method.Parameters[1].Type.TypeKind == TypeKind.Enum ? "round_mode" : "round_digits",
        "Log" when method.Parameters.Length == 2 => "log_base",
        "Log" => "logf", "Log2" => "log2f", "Log10" => "log10f", "Exp" => "expf", "Pow" => "powf",
        "Cbrt" => "cbrtf", "Sin" => "sinf", "Cos" => "cosf", "SinCos" => "sincosf", "Tan" => "tanf",
        "Asin" => "asinf", "Acos" => "acosf", "Atan" => "atanf", "Atan2" => "atan2f",
        "Sinh" => "sinhf", "Cosh" => "coshf", "Tanh" => "tanhf",
        "Asinh" => "asinhf", "Acosh" => "acoshf", "Atanh" => "atanhf",
        "BitIncrement" => "bit_increment", "BitDecrement" => "bit_decrement",
        "MaxMagnitude" => "max_magnitude", "MinMagnitude" => "min_magnitude", "Sign" => "sign",
        "ILogB" => "ilogbf", "ScaleB" => "scalbnf", "IEEERemainder" => "remainderf",
        "FusedMultiplyAdd" => "fmaf", "ReciprocalEstimate" => "reciprocal",
        "ReciprocalSqrtEstimate" => "reciprocal_sqrt",
        _ => throw Compiler.Error(site, $"Unsupported method '{method}'.")
    };

    // Both direct calls and method adapters pass local.get expressions. Reusing
    // an operand here never repeats evaluation of the source argument.
    public string MathCall(IMethodSymbol method, string code, string destination, string[] args, IInvocationOperation? invocation = null)
    {
        var x = args[0];
        if (code.StartsWith("f32.", StringComparison.Ordinal)) return $"({code} {string.Join(' ', args)})";
        switch (code)
        {
            case "reciprocal": return $"(f32.div (f32.const 1) {x})";
            case "reciprocal_sqrt": return $"(f32.div (f32.const 1) (f32.sqrt {x}))";
            case "sign":
                return $"(block (result i32) (if (f32.ne {x} {x}) (then unreachable)) " +
                    $"(i32.sub (f32.gt {x} (f32.const 0)) (f32.lt {x} (f32.const 0))))";
            case "min_magnitude": case "max_magnitude":
                var y = args[1];
                var (compare, sign) = code == "min_magnitude" ? ("lt", "lt_s") : ("gt", "ge_s");
                var a = $"(f32.abs {x})";
                var b = $"(f32.abs {y})";
                return $"(select {x} {y} (i32.or (f32.ne {x} {x}) (i32.or (f32.{compare} {a} {b}) " +
                    $"(i32.and (f32.eq {a} {b}) (i32.{sign} (i32.reinterpret_f32 {x}) (i32.const 0))))))";
            case "bit_increment": case "bit_decrement":
                // IEEE 754 encodings run backwards on the negative half-line.
                // Both zeros step to the same subnormal in the requested direction.
                var (op, limit, first) = code == "bit_increment" ? ("add", "lt", 1) : ("sub", "gt", int.MinValue + 1);
                var infinity = code == "bit_increment" ? "inf" : "-inf";
                var step = $"(select (i32.const -1) (i32.const 1) (f32.lt {x} (f32.const 0)))";
                var next = $"(i32.{op} (i32.reinterpret_f32 {x}) {step})";
                return $"(select (f32.reinterpret_i32 (select (i32.const {first}) {next} (f32.eq {x} (f32.const 0)))) " +
                    $"{x} (f32.{limit} {x} (f32.const {infinity})))";
            case "ilogbf":
                var bits = $"(i32.reinterpret_f32 (f32.abs {x}))";
                var exponent = $"(i32.shr_u {bits} (i32.const 23))";
                // A subnormal with its top bit at position k represents [2^(k-149), 2^(k-148)).
                var subnormal = $"(i32.sub (i32.const -118) (i32.clz {bits}))";
                return $"(select (select (i32.const {int.MaxValue}) (i32.sub {exponent} (i32.const 127)) " +
                    $"(i32.eq {exponent} (i32.const 255))) (select {subnormal} (i32.const {int.MinValue}) {bits}) {exponent})";
            case "round_digits": case "round_mode": case "round_digits_mode":
                if (invocation != null && ConstantRound(invocation, x) is { } rounded) return rounded;
                if (code == "round_digits") args = [x, args[1], "(i32.const 0)"];
                if (code == "round_mode") args = [x, "(i32.const 0)", args[1]];
                code = "round_digits_mode";
                break;
        }
        mathImports.TryAdd(code, method);
        var call = $"(call $math_{code} {string.Join(' ', args)})";
        // The library packs both components into one i64. The destination has tuple alignment.
        return code == "sincosf"
            ? $"(i64.store align={Compiler.Layouts.AlignmentOf(method.ReturnType)} {destination} {call})" : call;
    }

    static string? ConstantRound(IInvocationOperation invocation, string x)
    {
        int digits = 0, mode = 0;
        foreach (var arg in invocation.Arguments)
        {
            if (arg.Parameter!.Ordinal == 0) continue;
            if (arg.Value.ConstantValue is not { HasValue: true, Value: int value }) return null;
            if (arg.Parameter.Type.TypeKind == TypeKind.Enum) mode = value;
            else digits = value;
        }
        if ((uint)digits > 6 || (uint)mode > 4) return "(unreachable)";
        var scale = $"(f32.const 1e{digits})";
        var scaled = digits == 0 ? x : $"(f32.mul {x} {scale})";
        var rounded = (MidpointRounding)mode switch
        {
            MidpointRounding.ToEven => $"(f32.nearest {scaled})",
            // Use the predecessor of 0.5 so adding the bias cannot round a value just below a tie up to it.
            MidpointRounding.AwayFromZero => $"(f32.trunc (f32.add {scaled} (f32.copysign (f32.const 0.49999997) {scaled})))",
            MidpointRounding.ToZero => $"(f32.trunc {scaled})",
            MidpointRounding.ToNegativeInfinity => $"(f32.floor {scaled})",
            _ => $"(f32.ceil {scaled})"
        };
        return digits == 0 ? rounded :
            $"(select (f32.div {rounded} {scale}) {x} (f32.lt (f32.abs {x}) (f32.const 1e8)))";
    }
}
