using System.Text;

namespace SynmerScript.Tests;

public class MathModules : Scripts
{
    internal static readonly Func<float, float>[] ExactUnary = [
        MathF.Abs, MathF.Ceiling, MathF.Floor, MathF.Truncate, MathF.Round,
        MathF.Sqrt, MathF.BitIncrement, MathF.BitDecrement
    ];
    internal static readonly Func<float, float>[] LibraryUnary = [
        MathF.Exp, MathF.Log, MathF.Log2, MathF.Log10, MathF.Cbrt,
        MathF.Sin, MathF.Cos, MathF.Tan, MathF.Asin, MathF.Acos, MathF.Atan,
        MathF.Sinh, MathF.Cosh, MathF.Tanh, MathF.Asinh, MathF.Acosh, MathF.Atanh
    ];
    internal static readonly Func<float, float, float>[] ExactBinary = [
        MathF.Min, MathF.Max, MathF.MinMagnitude, MathF.MaxMagnitude, MathF.CopySign, MathF.IEEERemainder
    ];

    readonly string optimized, unoptimized;

    public string Wasm(bool optimize) => optimize ? optimized : unoptimized;

    public MathModules()
    {
        var code = new StringBuilder("""
            using System;
            public static class M {
                const float Circle = MathF.PI;
                static float turn = MathF.Tau;
                static int order;
                static float Mark(int n) { order = order * 10 + n; return n; }
            """);
        var exports = new List<string>();

        void Entry(string name, string parameters, string body, string result = "float")
        {
            code.AppendLine($"public static {result} {name}({parameters}) {{ {body} }}");
            exports.Add($"M.{name}={name}");
        }

        // Both forms bind the same overload, including the two different Round(float, ...) adapters.
        void Pair(string name, string method, string result, params string[] types)
        {
            var args = types.Select((_, i) => $"a{i}").ToArray();
            var parameters = string.Join(", ", types.Zip(args, (t, a) => $"{t} {a}"));
            var values = string.Join(", ", args);
            Entry(name, parameters, $"return MathF.{method}({values});", result);
            Entry("Via" + name, parameters,
                $"Func<{string.Join(", ", types)}, {result}> f = MathF.{method}; return f({values});", result);
        }

        foreach (var f in ExactUnary.Concat(LibraryUnary))
            Pair(f.Method.Name, f.Method.Name, "float", "float");
        foreach (var f in ExactBinary)
            Pair(f.Method.Name, f.Method.Name, "float", "float", "float");
        foreach (var name in new[] { "ReciprocalEstimate", "ReciprocalSqrtEstimate" })
            Pair(name, name, "float", "float");
        foreach (var name in new[] { "Sign", "ILogB" })
            Pair(name, name, "int", "float");
        Pair("Pow", "Pow", "float", "float", "float");
        Pair("Atan2", "Atan2", "float", "float", "float");
        Pair("LogBase", "Log", "float", "float", "float");
        Pair("ScaleB", "ScaleB", "float", "float", "int");
        Pair("FusedMultiplyAdd", "FusedMultiplyAdd", "float", "float", "float", "float");
        Pair("Digits", "Round", "float", "float", "int");
        Pair("Mode", "Round", "float", "float", "MidpointRounding");
        Pair("DigitsMode", "Round", "float", "float", "int", "MidpointRounding");

        Entry("SinCos", "float x, bool sine", """
            var pair = MathF.SinCos(x);
            return sine ? pair.Sin : pair.Cos;
            """);
        Entry("ViaSinCos", "float x, bool sine", """
            Func<float, (float Sin, float Cos)> f = MathF.SinCos;
            var (s, c) = f(x);
            return sine ? s : c;
            """);
        Entry("NestedSinCos", "float x, bool sine", """
            (bool First, (float S, float C) Pair) result = (sine, MathF.SinCos(x));
            return result.First ? result.Pair.S : result.Pair.Item2;
            """);
        Entry("E", "", "return MathF.E;");
        Entry("PI", "", "return Circle;");
        Entry("Tau", "", "return turn;");
        Entry("Named", "", """
            order = 0;
            float angle = MathF.Atan2(x: Mark(1), y: Mark(2));
            return order == 12 ? angle : float.NaN;
            """);

        foreach (var mode in Enum.GetValues<MidpointRounding>())
        {
            Entry($"Const{mode}", "float x", $"return MathF.Round(x, MidpointRounding.{mode});");
            for (int digits = 0; digits <= 6; ++digits)
                Entry($"Const{mode}{digits}", "float x", $"return MathF.Round(x, {digits}, MidpointRounding.{mode});");
        }
        for (int digits = 0; digits <= 6; ++digits)
            Entry($"ConstDigits{digits}", "float x", $"return MathF.Round(x, {digits});");
        Entry("BadDigits", "float x", "return MathF.Round(x, 7);");
        Entry("BadMode", "float x", "return MathF.Round(x, 1, (MidpointRounding)5);");
        var source = code.AppendLine("}").ToString();
        var entries = exports.ToArray();
        optimized = Build("MathOpt", source, entries);
        unoptimized = Build("MathRaw", source, entries, "--no-opt");
    }
}

public class MathFTests(MathModules scripts) : IClassFixture<MathModules>
{
    static readonly float SmallestNormal = BitConverter.Int32BitsToSingle(0x00800000);
    static readonly float[] Inputs = [
        float.NaN, float.NegativeInfinity, float.MinValue, -100f, -3.5f, -1f, -0.75f,
        -SmallestNormal, -float.Epsilon, -0f, 0f, float.Epsilon, MathF.BitDecrement(SmallestNormal),
        SmallestNormal, 0.125f, 0.5f, 0.75f, MathF.BitDecrement(1f), 1f, MathF.BitIncrement(1f),
        MathF.PI / 2, 2f, 3.5f, 88f, 100f, float.MaxValue, float.PositiveInfinity
    ];

    static void Check(Runtime vm, string entry, float expected, int ulps, params object[] args)
    {
        float actual = Assert.IsType<float>(vm.Call(entry, args));
        int a = BitConverter.SingleToInt32Bits(actual), e = BitConverter.SingleToInt32Bits(expected);
        if (a == e || float.IsNaN(actual) && float.IsNaN(expected)) return;

        // Only nonzero finite values of the same sign may differ in the low bits.
        long distance = Math.Abs((long)a - e);
        if (distance <= ulps && (a ^ e) >= 0 && actual != 0 && expected != 0 &&
            float.IsFinite(actual) && float.IsFinite(expected)) return;
        Assert.Fail($"{entry}({string.Join(", ", args)}): expected {expected:R} (0x{e:X8}) within {ulps} ULP, got {actual:R} (0x{a:X8})");
    }

    static void Both(Runtime vm, string entry, float expected, int ulps, params object[] args)
    {
        Check(vm, entry, expected, ulps, args);
        Check(vm, "Via" + entry, expected, ulps, args);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConstantsAndArgumentOrder(bool optimize)
    {
        using var vm = new Runtime(scripts.Wasm(optimize));
        Check(vm, "E", MathF.E, 0);
        Check(vm, "PI", MathF.PI, 0);
        Check(vm, "Tau", MathF.Tau, 0);
        Check(vm, "Named", MathF.Atan2(2f, 1f), 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InstructionsAndBitPatterns(bool optimize)
    {
        using var vm = new Runtime(scripts.Wasm(optimize));
        foreach (float x in Inputs)
        {
            foreach (var f in MathModules.ExactUnary)
                Both(vm, f.Method.Name, f(x), 0, x);
            // The script contract specifies division even on CPUs with approximate reciprocal instructions.
            Both(vm, "ReciprocalEstimate", 1f / x, 0, x);
            Both(vm, "ReciprocalSqrtEstimate", 1f / MathF.Sqrt(x), 0, x);
            Assert.Equal(MathF.ILogB(x), vm.Call("ILogB", x));
            Assert.Equal(MathF.ILogB(x), vm.Call("ViaILogB", x));
            if (float.IsNaN(x)) continue;
            Assert.Equal(MathF.Sign(x), vm.Call("Sign", x));
            Assert.Equal(MathF.Sign(x), vm.Call("ViaSign", x));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BinaryAndScaling(bool optimize)
    {
        using var vm = new Runtime(scripts.Wasm(optimize));
        int[] exponents = [-150, -149, -127, -1, 0, 1, 23, 127, 128];
        foreach (float x in Inputs)
        {
            foreach (float y in Inputs)
                foreach (var f in MathModules.ExactBinary)
                    Both(vm, f.Method.Name, f(x, y), 0, x, y);
            foreach (int n in exponents)
                Both(vm, "ScaleB", MathF.ScaleB(x, n), 0, x, n);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FusedMultiplyAdd(bool optimize)
    {
        using var vm = new Runtime(scripts.Wasm(optimize));
        // The first product rounds to 1 before the addition if the multiply and add are split.
        (float, float, float)[] cases = [
            (MathF.BitIncrement(1f), MathF.BitDecrement(1f), -1f),
            (float.MaxValue, 2f, -float.MaxValue), (1.25f, 2.5f, -0.75f),
            (float.Epsilon, 0.5f, float.Epsilon), (-0f, 2f, -0f), (0f, -1f, 0f),
            (float.PositiveInfinity, 0f, 1f), (float.PositiveInfinity, 2f, float.NegativeInfinity),
            (float.NaN, 1f, 2f), (3f, float.NaN, 4f), (5f, 6f, float.NaN)
        ];
        foreach (var (x, y, z) in cases)
            Both(vm, "FusedMultiplyAdd", MathF.FusedMultiplyAdd(x, y, z), 0, x, y, z);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ElementaryFunctions(bool optimize)
    {
        using var vm = new Runtime(scripts.Wasm(optimize));
        foreach (float x in Inputs)
        {
            foreach (var f in MathModules.LibraryUnary)
                Both(vm, f.Method.Name, f(x), 4, x);
            foreach (float y in Inputs)
            {
                Both(vm, "Atan2", MathF.Atan2(x, y), 4, x, y);
                // Some MathF.Pow implementations return zero for epsilon raised to the successor of 1.
                Both(vm, "Pow", (float)Math.Pow(x, y), 4, x, y);
                Both(vm, "LogBase", MathF.Log(x, y), 4, x, y);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SinCosComponents(bool optimize)
    {
        using var vm = new Runtime(scripts.Wasm(optimize));
        foreach (float x in Inputs.Concat(new[] { -MathF.PI, MathF.Tau, 123456.75f, -1e20f }))
        {
            // Use double precision for argument reduction, including very large finite angles.
            float sin = (float)Math.Sin(x), cos = (float)Math.Cos(x);
            Both(vm, "SinCos", sin, 2, x, 1);
            Both(vm, "SinCos", cos, 2, x, 0);
            Check(vm, "NestedSinCos", sin, 2, x, 1);
            Check(vm, "NestedSinCos", cos, 2, x, 0);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RoundLowering(bool constant)
    {
        string name = constant ? "FixedRound" : "DynamicRound";
        string args = constant ? "2, MidpointRounding.ToNegativeInfinity" : "digits, mode";
        scripts.Build(name, $$"""
            using System;
            public static class R {
                public static float Run(float x, int digits, MidpointRounding mode) => MathF.Round(x, {{args}});
            }
            """, ["R.Run"], "--wat");
        string wat = File.ReadAllText(scripts.FilePath(name + ".wat"));
        const string import = "(import \"math\" \"round_digits_mode\"";
        if (constant)
        {
            Assert.Contains("f32.floor", wat);
            Assert.DoesNotContain(import, wat);
        }
        else Assert.Contains(import, wat);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RoundingOverloads(bool optimize)
    {
        using var vm = new Runtime(scripts.Wasm(optimize));
        float[] boundaries = [
            MathF.BitDecrement(0.5f), MathF.BitIncrement(0.5f), -0.5f, 2.5f, -2.5f,
            1.25f, -1.25f, 1.125f, -1.125f, 0.0000005f, -0.0000005f,
            MathF.BitDecrement(1e8f), 1e8f, MathF.BitIncrement(1e8f), -1e8f
        ];
        var modes = Enum.GetValues<MidpointRounding>();
        foreach (float x in Inputs.Concat(boundaries))
        {
            Both(vm, "Round", MathF.Round(x), 0, x);
            for (int digits = 0; digits <= 6; ++digits)
            {
                float expected = MathF.Round(x, digits);
                Both(vm, "Digits", expected, 0, x, digits);
                Check(vm, $"ConstDigits{digits}", expected, 0, x);
            }
            foreach (var mode in modes)
            {
                float expected = MathF.Round(x, mode);
                Both(vm, "Mode", expected, 0, x, (int)mode);
                Check(vm, $"Const{mode}", expected, 0, x);
                for (int digits = 0; digits <= 6; ++digits)
                {
                    expected = MathF.Round(x, digits, mode);
                    Both(vm, "DigitsMode", expected, 0, x, digits, (int)mode);
                    Check(vm, $"Const{mode}{digits}", expected, 0, x);
                }
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InvalidArgumentsTrap(bool optimize)
    {
        void Trap(string entry, params object[] args)
        {
            using var vm = new Runtime(scripts.Wasm(optimize));
            var error = Assert.Throws<TrapException>(() => vm.Call(entry, args));
            Assert.Equal(TrapCode.Unreachable, error.Type);
            Assert.Throws<ObjectDisposedException>(() => vm.Call("PI"));
        }

        Trap("BadDigits", 1f);
        Trap("BadMode", 1f);
        foreach (string prefix in new[] { "", "Via" })
        {
            Trap(prefix + "Sign", float.NaN);
            Trap(prefix + "Digits", 1.25f, -1);
            Trap(prefix + "Mode", 1.25f, 5);
            Trap(prefix + "DigitsMode", float.PositiveInfinity, 7, 0);
            Trap(prefix + "DigitsMode", float.NaN, 2, -1);
        }
    }
}
