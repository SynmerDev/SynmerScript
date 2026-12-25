using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;

namespace SynmerScript;

internal sealed record Dependency(string Module, string Sha256);
internal sealed record TypeReference(string Module, int Id);
internal sealed record VirtualMethod(string Method, int Slot, string Signature, string? Function);
internal sealed record InterfaceTarget(int? Slot, string? Function);
internal sealed record InterfaceMap(TypeReference Interface, InterfaceTarget?[] Targets);
internal sealed record ClassInfo(TypeReference? Base, bool IsAbstract, int SlotCount, VirtualMethod[] Methods,
    InterfaceMap[] Interfaces);
internal sealed record GenericStorage(TypeLayout Layout, byte[] Data);
internal sealed record GenericInstance(string Key, string Definition, bool Exported, GenericStorage? Statics);
internal sealed record TypeDefinition(int Id, string Name, string MetadataName, string Kind,
    string? Underlying, TypeLayout Layout, ClassInfo? Class, VirtualMethod[]? InterfaceMethods, GenericInstance? Generic = null)
{
    public static string MetadataNameOf(INamedTypeSymbol type) => type.ContainingType != null
        ? MetadataNameOf(type.ContainingType) + "+" + type.MetadataName
        : (type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString() + ".") + type.MetadataName;
}

internal sealed record ScriptInterface(int Abi, string Module, string ReferenceSha256, Dependency[] Dependencies,
    TypeDefinition[] Types, TypeLayout Statics, Dictionary<string, string> Links, string? SourceSha256);

// Development inputs are generated together. Bind the exact reference image to the layout used by codegen.
internal sealed class ScriptReference
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public MetadataReference Assembly { get; }
    public string[]? Sources { get; }
    public ScriptInterface Interface { get; }
    public Dependency Identity { get; }

    public ScriptReference(string path)
    {
        if (!path.EndsWith(".ref.dll", StringComparison.OrdinalIgnoreCase))
            throw new CompileException($"Expected a SynmerScript .ref.dll, got '{path}'.");
        byte[] image = File.ReadAllBytes(path);
        byte[] bytes = File.ReadAllBytes(path[..^8] + ".json");
        var api = JsonSerializer.Deserialize<ScriptInterface>(bytes, Json);
        if (api is not { Abi: 2 or 3 or 4 or 5, Module.Length: > 0, Types: not null, Statics: not null,
            Dependencies: not null, Links: not null } || api.ReferenceSha256 != Digest(image))
            throw new CompileException($"Mismatched reference assembly or incompatible manifest for '{path}'.");
        string package = path[..^8] + ".sources.json";
        if (api.SourceSha256 != null && File.Exists(package))
        {
            var source = File.ReadAllBytes(package);
            if (Digest(source) != api.SourceSha256)
                throw new CompileException($"Mismatched source package for '{api.Module}'.");
            Sources = JsonSerializer.Deserialize<string[]>(source)
                ?? throw new CompileException($"Invalid source package for '{api.Module}'.");
        }
        Interface = api;
        Identity = new(api.Module, Digest(bytes));
        Assembly = MetadataReference.CreateFromImage(image);
    }
}
