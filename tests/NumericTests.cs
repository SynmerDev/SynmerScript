namespace SynmerScript.Tests;

public class Numbers : Scripts
{
    public string Wasm { get; }

    public Numbers()
    {
        string[] methods = [
            "Wrap", "Extend", "Narrow", "Promote", "Inc", "Shift", "Step", "Product", "Add", "Sub", "Negate",
            "Carry", "Borrow", "Multiply", "UnsignedProduct", "Div", "Mod", "LongDiv", "LongMod", "UnsignedDiv",
            "Bits", "Compare", "Signed", "Unsigned", "ToByte", "ToInt", "Float", "Double", "Round", "Math",
            "Sin", "Cos", "Select", "And", "Or", "Constant", "Bool", "Byte", "Short", "Flag", "Literals", "NaN"
        ];
        Wasm = Build("Numbers", """
            using System;
            public enum Tag : byte { Zero }
            public static class N {
                public static int Wrap(int x) => unchecked(x + 1);
                public static long Extend(uint x, int y) => (long)x + (long)y;
                public static int Narrow(int x) => (sbyte)x + (byte)x + (short)x + (ushort)x;
                public static int Promote(byte a, byte b) => a + b;
                public static byte Inc(byte x) { checked { return ++x; } }
                public static byte Shift(byte x) { checked { x <<= 1; } return x; }
                public static Tag Step(Tag x) { checked { x++; } return x; }
                public static int Product(int a, int b) => checked(a * b);
                public static long Add(long a, long b) => checked(a + b);
                public static long Sub(long a, long b) => checked(a - b);
                public static long Negate(long a) => checked(-a);
                public static ulong Carry(ulong a, ulong b) => checked(a + b);
                public static ulong Borrow(ulong a, ulong b) => checked(a - b);
                public static long Multiply(long a, long b) => checked(a * b);
                public static ulong UnsignedProduct(ulong a, ulong b) => checked(a * b);
                public static int Div(int a, int b) => a / b;
                public static int Mod(int a, int b) => a % b;
                public static long LongDiv(long a, long b) => a / b;
                public static long LongMod(long a, long b) => a % b;
                public static uint UnsignedDiv(uint a, uint b) => a / b;
                public static long Bits(int a, int n, long b) => ((a >>> n) ^ (a >> n)) + (b << n);
                public static bool Compare(uint a, uint b) => a > b;
                public static int Signed(uint x) => checked((int)x);
                public static uint Unsigned(int x) => checked((uint)x);
                public static byte ToByte(double x) => checked((byte)x);
                public static int ToInt(float x) => checked((int)x);
                public static float Float(double x) => (float)x;
                public static double Double(float x, uint y) => (double)x / y;
                public static float Round(float x) => MathF.Round(x);
                public static float Math(float x) => MathF.Sqrt(MathF.Abs(x)) + MathF.Floor(x)
                    + MathF.Ceiling(x) + MathF.Truncate(x);
                public static float Sin(float x) => MathF.Sin(x);
                public static float Cos(float x) => MathF.Cos(x);
                public static int Select(bool run) => run ? int.MinValue % -1 : (int)1.5f;
                public static bool And() => false && int.MinValue % -1 == 0;
                public static bool Or() => true || long.MinValue % -1 == 0;
                public static long Constant() => long.MinValue % -1;
                public static bool Bool(bool b) => b;
                public static sbyte Byte(sbyte b) => b;
                public static ushort Short(ushort n) => n;
                public static Tag Flag(Tag tag) => tag;
                public static bool Literals() {
                    var i = 2147483648;
                    var d = 16777217.0;
                    var f = 16777217.0f;
                    return (i >> 31) == 1 && d > f;
                }
                public static float NaN() => float.NaN;
            }
            """, methods.Select(m => $"N.{m}={m}").ToArray(), "--wat");
    }
}

public class NumericTests(Numbers script) : IClassFixture<Numbers>
{
    [Fact]
    public void IntegerResults()
    {
        using var vm = new Runtime(script.Wasm);
        Assert.Equal(int.MinValue, vm.Call("Wrap", int.MaxValue));
        Assert.Equal(4294967294L, vm.Call("Extend", uint.MaxValue, -1));
        Assert.Equal(-1 + 255 - 1 + 65535, vm.Call("Narrow", -1));
        Assert.Equal(510, vm.Call("Promote", 255, 255));
        Assert.Equal(1, vm.Call("Literals"));
        Assert.Equal(255, vm.Call("Inc", 254));
        Assert.Equal(254, vm.Call("Shift", 127));
        Assert.Equal(255, vm.Call("Step", 254));
        Assert.Equal(2147395600, vm.Call("Product", 46340, 46340));
        Assert.Equal(long.MaxValue, vm.Call("Add", long.MaxValue - 1, 1L));
        Assert.Equal(long.MinValue, vm.Call("Sub", long.MinValue + 1, 1L));
        Assert.Equal(0L, vm.Call("Multiply", 0L, long.MinValue));
        Assert.Equal(-42L, vm.Call("Multiply", -7L, 6L));
        Assert.Equal(-1L, vm.Call("UnsignedProduct", ulong.MaxValue, 1UL));
        Assert.Equal(-2, vm.Call("Div", -7, 3));
        Assert.Equal(-1, vm.Call("Mod", -7, 3));
        Assert.Equal(int.MaxValue, vm.Call("UnsignedDiv", uint.MaxValue, 2u));
        Assert.Equal(1, vm.Call("Compare", uint.MaxValue, 0u));
        Assert.Equal(((-4 >>> 65) ^ (-4 >> 65)) + (3L << 65), vm.Call("Bits", -4, 65, 3L));
        Assert.Equal(1, vm.Call("Select", 0));
        Assert.Equal(0, vm.Call("And"));
        Assert.Equal(1, vm.Call("Or"));
        Assert.Equal(1, vm.Call("Bool", 1));
        Assert.Equal(-128, vm.Call("Byte", -128));
        Assert.Equal(65535, vm.Call("Short", 65535));
        Assert.Equal(231, vm.Call("Flag", 231));
    }

    [Fact]
    public void FloatingPointAndMath()
    {
        using var vm = new Runtime(script.Wasm);
        Assert.Equal(-3, vm.Call("ToInt", -3.99f));
        Assert.Equal(255, vm.Call("ToByte", 255.99));
        Assert.Equal(0, vm.Call("ToByte", -0.9));
        Assert.Equal(16777216f, vm.Call("Float", 16777217d));
        Assert.Equal(1.0 / uint.MaxValue, vm.Call("Double", 1f, uint.MaxValue));
        Assert.Equal(double.NegativeInfinity, vm.Call("Double", -1f, 0u));
        Assert.True(double.IsNaN(Assert.IsType<double>(vm.Call("Double", 0f, 0u))));
        Assert.True(float.IsNegative(Assert.IsType<float>(vm.Call("Float", -0d))));
        Assert.Equal(2f, vm.Call("Round", 2.5f));
        Assert.Equal(4f, vm.Call("Round", 3.5f));
        Assert.Equal(-5.5f, vm.Call("Math", -2.25f));
        Assert.Equal(MathF.Sin(0.75f), vm.Call("Sin", 0.75f));
        Assert.Equal(MathF.Cos(-0.75f), vm.Call("Cos", -0.75f));
        Assert.True(float.IsNaN(Assert.IsType<float>(vm.Call("Cos", float.PositiveInfinity))));
        Assert.True(float.IsNaN(Assert.IsType<float>(vm.Call("NaN"))));
        var wat = File.ReadAllText(script.FilePath("Numbers.wat"));
        foreach (var op in new[] { "sqrt", "abs", "floor", "ceil", "trunc", "nearest" })
            Assert.Contains($"(f32.{op} ", wat);
        Assert.Contains("(import \"math\" \"sinf\"", wat);
        Assert.Contains("(import \"math\" \"cosf\"", wat);
        Assert.DoesNotContain("ss_push", wat);
    }

    [Theory]
    [InlineData("Inc", 255)]
    [InlineData("Step", 255)]
    [InlineData("Shift", 128)]
    [InlineData("Product", 46341, 46341)]
    [InlineData("Add", long.MaxValue, 1L)]
    [InlineData("Sub", long.MinValue, 1L)]
    [InlineData("Negate", long.MinValue)]
    [InlineData("Carry", ulong.MaxValue, 1UL)]
    [InlineData("Borrow", 0UL, 1UL)]
    [InlineData("Multiply", long.MaxValue, 2L)]
    [InlineData("Multiply", -1L, long.MinValue)]
    [InlineData("UnsignedProduct", ulong.MaxValue, 2UL)]
    [InlineData("Div", 1, 0)]
    [InlineData("Mod", 1, 0)]
    [InlineData("Div", int.MinValue, -1)]
    [InlineData("Mod", int.MinValue, -1)]
    [InlineData("LongDiv", long.MinValue, -1L)]
    [InlineData("LongMod", long.MinValue, -1L)]
    [InlineData("Signed", uint.MaxValue)]
    [InlineData("Unsigned", -1)]
    [InlineData("ToInt", float.NaN)]
    [InlineData("ToInt", float.NegativeInfinity)]
    [InlineData("ToInt", 2147483648f)]
    [InlineData("ToByte", 256d)]
    [InlineData("ToByte", -1d)]
    [InlineData("Select", 1)]
    [InlineData("Constant")]
    [InlineData("Bool", 2)]
    [InlineData("Byte", -129)]
    [InlineData("Short", 65536)]
    [InlineData("Flag", -1)]
    public void Traps(string entry, params object[] args)
    {
        using var vm = new Runtime(script.Wasm);
        Assert.Throws<TrapException>(() => vm.Call(entry, args));
        Assert.Throws<ObjectDisposedException>(() => vm.Collect());
    }

    [Theory]
    [InlineData("Wrap", "0xffffffff", "0")]
    [InlineData("Wrap", "4294967295", "0")]
    [InlineData("Negate", "0xffffffffffffffff", "1")]
    [InlineData("Negate", "18446744073709551615", "1")]
    [InlineData("Negate", "-42", "42")]
    [InlineData("Float", "3.25", "3.25")]
    [InlineData("Round", "3.5", "4")]
    public void CliNumbers(string entry, string input, string expected)
    {
        var output = script.Host(script.Wasm, entry, input);
        output.Success();
        Assert.Equal(expected, output.Stdout);
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("Wrap")]
    [InlineData("Wrap", "bad")]
    [InlineData("Wrap", "4294967296")]
    [InlineData("Wrap", "1", "2")]
    public void CliErrors(params string[] args)
    {
        var output = script.Host([script.Wasm, .. args]);
        Assert.Equal(1, output.Code);
        Assert.NotEmpty(output.Stderr);
    }
}
