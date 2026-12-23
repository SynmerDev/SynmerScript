using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace SynmerScript;

internal static class Binaryen
{
    public static async Task<byte[]> Compile(string wat, byte[] manifest, string? tool, bool optimize)
    {
        var bundled = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../.tools/binaryen-version_123/bin/wasm-opt.exe"));
        // Windows builds of wasm-opt may translate binary stdout line endings.
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var start = new ProcessStartInfo(tool ?? (File.Exists(bundled) ? bundled : "wasm-opt"))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            ArgumentList = { "-", "--enable-bulk-memory", "--enable-sign-ext",
                optimize ? "-O2" : "-O0", "-o", path }
        };
        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Win32Exception ex)
        {
            throw new CompileException($"Cannot start {start.FileName}. Run dotnet build -t:Bootstrap on Windows x64 or pass --wasm-opt. {ex.Message}");
        }
        using var bytes = new MemoryStream();
        try
        {
            var errors = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteAsync(wat);
            process.StandardInput.Close();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new CompileException($"Binaryen failed: {await errors}");
            using var wasm = File.OpenRead(path);
            wasm.CopyTo(bytes);
        }
        finally
        {
            File.Delete(path);
        }

        // WebAssembly custom sections have a length-prefixed UTF-8 name followed by opaque bytes.
        using var writer = new BinaryWriter(bytes);
        writer.Write((byte)0);
        const string sectionName = "synmer";
        writer.Write7BitEncodedInt(1 + sectionName.Length + manifest.Length);
        writer.Write(sectionName);
        writer.Write(manifest);
        return bytes.ToArray();
    }
}
