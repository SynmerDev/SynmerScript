using System.Globalization;
using System.Text.Json;
using SynmerScript.Host;
using Wasmtime;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 2 || args.Contains("--help"))
{
    Console.WriteLine("SynmerScript.Host [--dependency Other.wasm]... Module.wasm Entry [numbers...]");
    return args.Contains("--help") ? 0 : 1;
}

try
{
    var dependencies = new List<string>();
    int index = 0;
    while (index < args.Length && args[index] == "--dependency")
    {
        if (++index == args.Length) throw new ArgumentException("Missing dependency path.");
        dependencies.Add(args[index++]);
    }
    if (args.Length - index < 2) throw new ArgumentException("Expected a module path and an entry name.");
    using var vm = new Runtime(args[index++], dependencies);
    string alias = args[index++];
    var (function, handles) = vm.Entry(vm.ModuleName, alias);
    if (handles.Contains(true)) throw new ArgumentException("Use the C# Runtime API for entries with object handles.");
    if (args.Length - index != handles.Length) throw new ArgumentException($"Expected {handles.Length} arguments.");
    var values = new object[handles.Length];
    for (int i = 0; i < values.Length; ++i)
    {
        string value = args[index + i];
        values[i] = function.Parameters[i] switch
        {
            // Box before the numeric arms can be promoted to double.
            ValueKind.Int32 => (object)ParseInt32(value),
            ValueKind.Int64 => ParseInt64(value),
            ValueKind.Float32 => float.Parse(value, NumberStyles.Float),
            ValueKind.Float64 => double.Parse(value, NumberStyles.Float),
            _ => throw new ArgumentException("Expected a numeric parameter.")
        };
    }
    var result = vm.Call(alias, values);
    if (result != null) Console.WriteLine(result);
    return 0;
}
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
    ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or
    WasmtimeException or FormatException or OverflowException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static int ParseInt32(string text) => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
    ? int.Parse(text.AsSpan(2), NumberStyles.HexNumber)
    : text.StartsWith('-') ? int.Parse(text) : (int)uint.Parse(text);

static long ParseInt64(string text) => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
    ? long.Parse(text.AsSpan(2), NumberStyles.HexNumber)
    : text.StartsWith('-') ? long.Parse(text) : (long)ulong.Parse(text);
