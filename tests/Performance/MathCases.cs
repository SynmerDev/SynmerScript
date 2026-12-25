using System;

public static class MathCases
{
    // Keep a full cycle in the domain of each function, including inverse functions.
    static float Signed(int i) => ((i & 1023) - 384) / 128f;
    static float Positive(int i) => ((i & 1023) + 1) / 128f;
    static float Unit(int i) => ((i & 1023) - 384) / 1024f;

    public static float SignedLoop(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += Signed(i + seed);
        return sum;
    }

    public static float PositiveLoop(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += Positive(i + seed);
        return sum;
    }

    public static float UnitLoop(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += Unit(i + seed);
        return sum;
    }

    public static float Abs(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Abs(Signed(i + seed));
        return sum;
    }

    public static float Floor(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Floor(Signed(i + seed));
        return sum;
    }

    public static float Ceiling(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Ceiling(Signed(i + seed));
        return sum;
    }

    public static float Truncate(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Truncate(Signed(i + seed));
        return sum;
    }

    public static float Round(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Round(Signed(i + seed));
        return sum;
    }

    public static float Sign(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Sign(Signed(i + seed));
        return sum;
    }

    public static float BitIncrement(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.BitIncrement(Signed(i + seed));
        return sum;
    }

    public static float BitDecrement(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.BitDecrement(Signed(i + seed));
        return sum;
    }

    public static float Min(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Min(Signed(i + seed), -1.25f);
        return sum;
    }

    public static float Max(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Max(Signed(i + seed), -1.25f);
        return sum;
    }

    public static float MinMagnitude(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.MinMagnitude(Signed(i + seed), -1.25f);
        return sum;
    }

    public static float MaxMagnitude(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.MaxMagnitude(Signed(i + seed), -1.25f);
        return sum;
    }

    public static float CopySign(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.CopySign(1.25f, Signed(i + seed));
        return sum;
    }

    public static float Sqrt(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Sqrt(Positive(i + seed));
        return sum;
    }

    public static float ReciprocalEstimate(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.ReciprocalEstimate(Positive(i + seed));
        return sum;
    }

    public static float ReciprocalSqrtEstimate(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.ReciprocalSqrtEstimate(Positive(i + seed));
        return sum;
    }

    public static float ILogB(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.ILogB(Positive(i + seed));
        return sum;
    }

    public static float RoundDigits(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Round(Signed(i + seed), 1);
        return sum;
    }

    public static float RoundDigitsDynamic(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Round(Signed(i + seed), seed);
        return sum;
    }

    public static float RoundMode(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Round(Signed(i + seed), MidpointRounding.AwayFromZero);
        return sum;
    }

    public static float RoundModeDynamic(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Round(Signed(i + seed), (MidpointRounding)seed);
        return sum;
    }

    public static float RoundDigitsMode(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Round(Signed(i + seed), 1, MidpointRounding.AwayFromZero);
        return sum;
    }

    public static float RoundDigitsModeDynamic(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Round(Signed(i + seed), seed, (MidpointRounding)seed);
        return sum;
    }

    public static float ScaleB(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.ScaleB(Signed(i + seed), 3);
        return sum;
    }

    public static float IEEERemainder(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.IEEERemainder(Signed(i + seed), 1.25f);
        return sum;
    }

    public static float MultiplyAdd(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += Signed(i + seed) * 1.1f + 0.3f;
        return sum;
    }

    public static float FusedMultiplyAdd(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.FusedMultiplyAdd(Signed(i + seed), 1.1f, 0.3f);
        return sum;
    }

    public static float Exp(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Exp(Signed(i + seed));
        return sum;
    }

    public static float Cbrt(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Cbrt(Signed(i + seed));
        return sum;
    }

    public static float Sin(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Sin(Signed(i + seed));
        return sum;
    }

    public static float Cos(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Cos(Signed(i + seed));
        return sum;
    }

    public static float Tan(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Tan(Signed(i + seed));
        return sum;
    }

    public static float Atan(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Atan(Signed(i + seed));
        return sum;
    }

    public static float Sinh(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Sinh(Signed(i + seed));
        return sum;
    }

    public static float Cosh(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Cosh(Signed(i + seed));
        return sum;
    }

    public static float Tanh(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Tanh(Signed(i + seed));
        return sum;
    }

    public static float Asinh(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Asinh(Signed(i + seed));
        return sum;
    }

    public static float Log(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Log(Positive(i + seed));
        return sum;
    }

    public static float Log2(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Log2(Positive(i + seed));
        return sum;
    }

    public static float Log10(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Log10(Positive(i + seed));
        return sum;
    }

    public static float LogBase(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Log(Positive(i + seed), 3f);
        return sum;
    }

    public static float Pow(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Pow(Positive(i + seed), 1.5f);
        return sum;
    }

    public static float Asin(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Asin(Unit(i + seed));
        return sum;
    }

    public static float Acos(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Acos(Unit(i + seed));
        return sum;
    }

    public static float Atanh(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Atanh(Unit(i + seed));
        return sum;
    }

    public static float Acosh(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Acosh(Positive(i + seed) + 1f);
        return sum;
    }

    public static float Atan2(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += MathF.Atan2(Signed(i + seed), 0.75f);
        return sum;
    }

    public static float SinCos(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i)
        {
            var x = Signed(i + seed);
            var pair = MathF.SinCos(x);
            sum += pair.Sin + pair.Cos;
        }
        return sum;
    }

    public static float SinAndCos(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i)
        {
            var x = Signed(i + seed);
            sum += MathF.Sin(x) + MathF.Cos(x);
        }
        return sum;
    }

    public static float SinCosWide(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i)
        {
            var x = Signed(i + seed) * 4096f;
            var pair = MathF.SinCos(x);
            sum += pair.Sin + pair.Cos;
        }
        return sum;
    }

    public static float SinAndCosWide(int count, int seed)
    {
        float sum = 0;
        for (int i = 0; i < count; ++i)
        {
            var x = Signed(i + seed) * 4096f;
            sum += MathF.Sin(x) + MathF.Cos(x);
        }
        return sum;
    }

    public static float SqrtDelegate(int count, int seed)
    {
        Func<float, float> apply = MathF.Sqrt;
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += apply(Positive(i + seed));
        return sum;
    }

    public static float SinDelegate(int count, int seed)
    {
        Func<float, float> apply = MathF.Sin;
        float sum = 0;
        for (int i = 0; i < count; ++i) sum += apply(Signed(i + seed));
        return sum;
    }
}
