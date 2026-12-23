global using SynmerScript.Host;
global using Wasmtime;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace SynmerScript.Tests;

public class Scripts : IDisposable
{
    static readonly string Compiler = typeof(Scripts).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "Compiler").Value!;
    readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("SynmerScript-");

    public string FilePath(string name) => Path.Combine(directory.FullName, name);

    public string Source(string name, string text)
    {
        var path = FilePath(name + ".cs");
        File.WriteAllText(path, text);
        return path;
    }

    public record Output(int Code, string Stdout, string Stderr)
    {
        public void Success() => Assert.True(Code == 0, $"Exit {Code}\n{Stderr}\n{Stdout}");

        public void Failure(string message)
        {
            Assert.True(Code == 1 && Stderr.Contains(message, StringComparison.Ordinal),
                $"Expected exit 1 and '{message}'. Got exit {Code}\n{Stderr}\n{Stdout}");
        }
    }

    Output Run(string assembly, string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory.FullName,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            ArgumentList = { assembly }
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"Timeout running {assembly} {string.Join(' ', args)}");
        }
        return new(process.ExitCode, output.GetAwaiter().GetResult().Trim(), error.GetAwaiter().GetResult().Trim());
    }

    public Output Compile(params string[] args) => Run(Compiler, args);
    public Output Host(params string[] args) => Run(typeof(Runtime).Assembly.Location, args);

    public string Build(string name, string source, string[] exports, params string[] options)
    {
        var wasm = FilePath(name + ".wasm");
        Compile([Source(name, source), "-o", wasm, .. exports.SelectMany(e => new[] { "--export", e }), .. options]).Success();
        return wasm;
    }

    public static JsonElement Manifest(string wasm) =>
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.ChangeExtension(wasm, ".json")));

    public void Dispose() => directory.Delete(recursive: true);
}
