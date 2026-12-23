using System.Globalization;
using System.Text;
using SynmerScript;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length == 0 || args.Contains("--help"))
{
    Console.WriteLine("""
        SynmerScript   [-o Module.wasm] [--export Namespace.Type.Method[=alias]]...
                      [--library [--publish-source] [--instantiate TypeOrMethod]...] [--reference Other.ref.dll]...
                      [--no-opt] [--wat] [--wasm-opt path] Source.cs...
        Writes Module.wasm, Module.json and Module.ref.dll. Use --library to publish methods for other scripts.
        --publish-source writes ALL input files to Module.sources.json for downstream specialization.
        --instantiate accepts e.g. 'Game.Box<int>' or 'Game.Algorithms.Id<int>'.
        """);
    return args.Length == 0 ? 1 : 0;
}

try
{
    var files = new List<string>();
    var exports = new List<string>();
    var instances = new List<string>();
    bool publish = false;
    var references = new List<ScriptReference>();
    string? output = null, binaryen = null;
    bool optimize = true, writeWat = false, library = false;
    for (int i = 0; i < args.Length; ++i)
    {
        string Next() => i + 1 < args.Length ? args[++i] : throw new CompileException($"Missing value for '{args[i]}'.");
        switch (args[i])
        {
            case "-o": output = Next(); break;
            case "--export": exports.Add(Next()); break;
            case "--reference": references.Add(new(Next())); break;
            case "--publish-source": publish = true; break;
            case "--instantiate": instances.Add(Next()); break;
            case "--library": library = true; break;
            case "--wasm-opt": binaryen = Next(); break;
            case "--no-opt": optimize = false; break;
            case "--wat": writeWat = true; break;
            default:
                if (!args[i].EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    throw new CompileException($"Expected a .cs source file, got '{args[i]}'.");
                files.Add(args[i]);
                break;
        }
    }
    if (files.Count == 0) throw new CompileException("No source files supplied.");
    output ??= Path.ChangeExtension(files[0], ".wasm");
    if (!output.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase))
        throw new CompileException("Output must have a .wasm extension.");
    if (!library && (publish || instances.Count > 0))
        throw new CompileException("--publish-source and --instantiate require --library.");
    var compiler = new Compiler(Path.GetFileNameWithoutExtension(output), files, references, instances);
    var sources = publish ? compiler.SourcePackage() : null;
    var module = new WasmModule(compiler, library);
    var wat = module.Emit(exports);
    var assembly = compiler.ReferenceAssembly();
    var manifest = module.Manifest(assembly, sources);
    var wasm = await Binaryen.Compile(wat, manifest, binaryen, optimize);
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
    File.WriteAllBytes(Path.ChangeExtension(output, ".ref.dll"), assembly);
    File.WriteAllBytes(Path.ChangeExtension(output, ".json"), manifest);
    if (sources != null) File.WriteAllBytes(Path.ChangeExtension(output, ".sources.json"), sources);
    if (writeWat) File.WriteAllText(Path.ChangeExtension(output, ".wat"), wat, new UTF8Encoding(false));
    File.WriteAllBytes(output, wasm);
    Console.WriteLine($"{output} ({wasm.Length} bytes)");
    return 0;
}
catch (Exception ex) when (ex is CompileException or IOException or UnauthorizedAccessException or
    ArgumentException or BadImageFormatException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
