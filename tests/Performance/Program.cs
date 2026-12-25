using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using SynmerScript.Host;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int SampleCount = 9;
Type[] suites = [typeof(MathCases), typeof(ScriptCases)];
var filters = args.Where(a => !a.StartsWith("--")).ToArray();
var allCases = suites.SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public)
        .Select(m => (Name: $"{t.Name}.{m.Name}", Run: m.CreateDelegate<Func<int, int, float>>())))
    .ToArray();
var cases = filters.Length == 0 ? allCases : allCases
    .Where(c => filters.Any(f => c.Name.Contains(f, StringComparison.OrdinalIgnoreCase))).ToArray();
if (cases.Length == 0 || args.Any(a => a.StartsWith("--") && a is not ("--list" or "--no-opt")))
{
    Console.Error.WriteLine("Usage: SynmerScript.Performance [--list] [--no-opt] [name-substring ...]");
    return 1;
}
if (args.Contains("--list"))
{
    foreach (var item in cases) Console.WriteLine(item.Name);
    return 0;
}

var directory = Directory.CreateTempSubdirectory("SynmerScript-Performance-");
try
{
    var compiler = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "Compiler").Value!;
    var wasm = Path.Combine(directory.FullName, "Performance.wasm");
    var start = new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false,
        ArgumentList = { compiler, "-o", wasm }
    };
    foreach (var suite in suites)
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, suite.Name + ".cs"));
    // Keep Binaryen's inlining decisions independent of the measurement filter.
    foreach (var item in allCases)
    {
        start.ArgumentList.Add("--export");
        start.ArgumentList.Add(item.Name);
    }
    bool optimize = !args.Contains("--no-opt");
    if (!optimize) start.ArgumentList.Add("--no-opt");
    using var process = Process.Start(start)!;
    process.WaitForExit();
    if (process.ExitCode != 0) return process.ExitCode;

    using var runtime = new Runtime(wasm, fuel: null);
    var configuration = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
    Console.WriteLine($"Wasm {(optimize ? "-O2" : "-O0")} | fuel off | .NET {Environment.Version} {configuration} | {Environment.OSVersion}");
    Console.WriteLine($"Median ns/op and [min, max] over {SampleCount} samples. C# is the baseline.");
    Console.WriteLine($"{"Case",-37} {"C# ns/op",10} {"Wasm ns/op",11} {"Wasm/C#",9} {"C# [min, max]",20} {"Wasm [min, max]",20} {"C# ops",10} {"Wasm ops",10} {"checksum",14}");
    foreach (var item in cases)
    {
        runtime.Collect();
        Measure(runtime, item.Name, item.Run);
    }
    return 0;
}
finally
{
    directory.Delete(recursive: true);
}

static void Measure(Runtime runtime, string name, Func<int, int, float> baseline)
{
    const int seed = 1;
    int count = baseline.Method.Name == nameof(ScriptCases.HostCall) ? 1 : 16384;
    object[] arguments = [count, seed];
    float expected = baseline(count, seed);
    float result = (float)runtime.Call(name, arguments)!;
    // Native reciprocal estimates and libm results can differ from Wasm.
    float tolerance = baseline.Method.Name is nameof(MathCases.ReciprocalEstimate) or
        nameof(MathCases.ReciprocalSqrtEstimate) ? 0.001f : 0.00001f;
    if (!float.IsFinite(result) || !float.IsFinite(expected) ||
        MathF.Abs(result - expected) > tolerance * MathF.Max(count, MathF.Abs(expected)))
        throw new InvalidOperationException($"{name}: expected {expected}, got {result}");

    // Keep the choice of target outside the hot loop and avoid boxing native results.
    double Sample(bool native, int calls)
    {
        float value = 0;
        object? boxed = null;
        long start = Stopwatch.GetTimestamp();
        if (native)
        {
            for (int i = 0; i < calls; i++) value = baseline(count, seed);
        }
        else
        {
            for (int i = 0; i < calls; i++) boxed = runtime.Call(name, arguments);
        }
        double elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
        float last = native ? value : (float)boxed!;
        float first = native ? expected : result;
        if (last != first)
            throw new InvalidOperationException($"{name} {(native ? "C#" : "Wasm")}: checksum changed from {first} to {last}");
        return elapsed;
    }

    int WarmUp(bool native)
    {
        // Allow the .NET JIT to promote hot loops before fixing the native batch size.
        long start = Stopwatch.GetTimestamp();
        int calls = 1;
        while (true)
        {
            if (Sample(native, calls) < 10_000_000) calls *= 2;
            else if (!native || Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 250) return calls;
        }
    }

    int csCalls = WarmUp(true), wasmCalls = WarmUp(false);
    int csOps = csCalls * count, wasmOps = wasmCalls * count;
    var cs = new double[SampleCount];
    var wasm = new double[cs.Length];
    for (int i = 0; i < cs.Length; i++)
    {
        // Alternate which runtime goes first to reduce bias from changes in system load.
        if (i % 2 == 0) cs[i] = Sample(true, csCalls) / csOps;
        wasm[i] = Sample(false, wasmCalls) / wasmOps;
        if (i % 2 != 0) cs[i] = Sample(true, csCalls) / csOps;
    }
    Array.Sort(cs);
    Array.Sort(wasm);
    int mid = cs.Length / 2;
    static string Range(double[] samples) => $"[{samples[0]:F3}, {samples[^1]:F3}]";
    Console.WriteLine($"{name,-37} {cs[mid],10:F3} {wasm[mid],11:F3} {wasm[mid] / cs[mid],8:F2}x " +
        $"{Range(cs),20} {Range(wasm),20} {csOps,10} {wasmOps,10} {result,14:G9}");
}
