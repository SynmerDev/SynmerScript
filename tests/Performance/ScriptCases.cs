using System;
using System.Runtime.CompilerServices;

public static class ScriptCases
{
    public static float HostCall(int count, int seed) => count + seed;

    interface IUpdate
    {
        int Apply(int x);
    }

    abstract class Update
    {
        public abstract int Apply(int x);
    }

    sealed class Offset : Update, IUpdate
    {
        readonly int delta;

        public Offset(int delta) => this.delta = delta;
        public int Direct(int x) => (x + delta) & 255;
        public override int Apply(int x) => (x + delta) & 255;
    }

    public static float Inline(int count, int seed)
    {
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += (i + seed) & 255;
        return sum;
    }

    interface IStep
    {
        static abstract int Apply(int x, int delta);
    }

    struct Step : IStep
    {
        public static int Apply(int x, int delta) => (x + delta) & 255;
    }

    static int Accumulate<T>(int count, int seed) where T : IStep
    {
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += T.Apply(i, seed);
        return sum;
    }

    public static float GenericStatic(int count, int seed) => Accumulate<Step>(count, seed);

    public static float Direct(int count, int seed)
    {
        var update = new Offset(seed);
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += update.Direct(i);
        return sum;
    }

    public static float Virtual(int count, int seed)
    {
        Update update = new Offset(seed);
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += update.Apply(i);
        return sum;
    }

    public static float Interface(int count, int seed)
    {
        IUpdate update = new Offset(seed);
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += update.Apply(i);
        return sum;
    }

    public static float Delegate(int count, int seed)
    {
        Func<int, int> apply = new Offset(seed).Direct;
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += apply(i);
        return sum;
    }

    public static float Closure(int count, int seed)
    {
        Func<int, int> apply = x => (x + seed) & 255;
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += apply(i);
        return sum;
    }

    public static float Allocate(int count, int seed)
    {
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += new Offset(seed).Direct(i);
        return sum;
    }

    static Func<int, int> Capture(int delta) => x => (x + delta) & 255;

    public static float AllocateClosure(int count, int seed)
    {
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += Capture(seed)(i);
        return sum;
    }

    [InlineArray(64)]
    struct Buffer
    {
        int first;
    }

    static Buffer Fill(int seed)
    {
        Buffer data = default;
        for (int i = 0; i < 64; ++i) data[i] = i + seed;
        return data;
    }

    static int Read(Buffer data, int i) => data[i];
    static int Borrow(in Buffer data, int i) => data[i];

    public static float StructValue(int count, int seed)
    {
        var data = Fill(seed);
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += Read(data, i & 63);
        return sum;
    }

    public static float StructIn(int count, int seed)
    {
        var data = Fill(seed);
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += Borrow(in data, i & 63);
        return sum;
    }

    public static float ArrayIndex(int count, int seed)
    {
        var data = Fill(seed);
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += data[i & 63];
        return sum;
    }

    public static float SpanIndex(int count, int seed)
    {
        var data = Fill(seed);
        ReadOnlySpan<int> view = data;
        int sum = 0;
        for (int i = 0; i < count; ++i) sum += view[i & 63];
        return sum;
    }

    public static float ArrayForeach(int count, int seed)
    {
        var data = Fill(seed);
        int sum = 0;
        for (int i = 0; i < count; i += 64)
            foreach (int x in data) sum += x;
        return sum;
    }

    public static float SpanForeach(int count, int seed)
    {
        var data = Fill(seed);
        ReadOnlySpan<int> view = data;
        int sum = 0;
        for (int i = 0; i < count; i += 64)
            foreach (int x in view) sum += x;
        return sum;
    }

    struct Point
    {
        public float X, Y;

        public Point Rotate(float angle)
        {
            var (sin, cos) = MathF.SinCos(angle);
            return new Point { X = X * cos - Y * sin, Y = X * sin + Y * cos };
        }
    }

    public static float Rotate(int count, int seed)
    {
        var point = new Point { X = seed, Y = 2 };
        float sum = 0;
        for (int i = 0; i < count; ++i)
        {
            var next = point.Rotate((i & 1023) * (MathF.PI / 2048f));
            sum += next.X + next.Y;
        }
        return sum;
    }
}
