using System.Text;
using Microsoft.CodeAnalysis;

namespace SynmerScript;

internal sealed partial class WasmModule
{
    string BindEntries(List<string> exports)
    {
        if (exports.Count == 0) return "";
        var lookup = Compiler.Methods.Keys.Where(m => m.DeclaredAccessibility == Accessibility.Public &&
                (m.MethodKind == MethodKind.Ordinary && !(m.IsStatic && m.IsAbstract) ||
                 m.MethodKind == MethodKind.Constructor && !m.ContainingType.IsAbstract))
            .ToLookup(m => $"{m.ContainingType}.{(m.MethodKind == MethodKind.Constructor ? "new" : m.Name)}" +
                (m.IsGenericMethod ? $"<{string.Join(",", m.TypeArguments)}>" : ""));
        var wrappers = new StringBuilder();
        foreach (var export in exports)
        {
            string[] parts = export.Split('=', 2);
            var targets = lookup[parts[0]].ToArray();
            if (targets.Length != 1)
                throw new CompileException($"--export '{parts[0]}' must identify exactly one public method.");
            string name = parts[^1];
            if (name.Length == 0 || entries.ContainsKey(name) || name.StartsWith("link_", StringComparison.Ordinal))
                throw new CompileException($"Invalid or duplicate export name '{name}'.");
            wrappers.AppendLine(Bind(targets[0], name));
        }
        return wrappers.ToString();
    }

    string Bind(IMethodSymbol method, string name)
    {
        bool ctor = method.MethodKind == MethodKind.Constructor;
        var result = ctor ? method.ContainingType : method.ReturnType;
        bool instance = !method.IsStatic && !ctor;
        var parameters = new List<string>();
        var handles = new List<bool>();
        var arguments = new List<string>();
        var locals = new List<string>();
        var body = new StringBuilder();
        if ((!method.IsStatic && method.ContainingType.IsValueType) ||
            (result.IsValueType && !method.ReturnsVoid && Compiler.Scalar(result) == SpecialType.None) ||
            method.Parameters.Any(p => p.RefKind != RefKind.None ||
                p.Type.IsValueType && Compiler.Scalar(p.Type) == SpecialType.None))
            throw Compiler.Error(Compiler.Site(method), "Host entries accept scalars, enums and managed objects only.");

        string Param(string wasm, bool handle = false)
        {
            string id = "$a" + parameters.Count;
            parameters.Add($"(param {id} {wasm})");
            handles.Add(handle);
            return $"(local.get {id})";
        }

        void Argument(ITypeSymbol type, bool nullable)
        {
            if (type.IsReferenceType)
            {
                var id = "$obj" + arguments.Count;
                locals.Add($"(local {id} i32)");
                var handle = Param("i64", handle: true);
                var reference = $"(local.get {id})";
                body.AppendLine($"(local.set {id} (call {Runtime("ss_root_get")} {handle}))");
                // ss_interface validates both membership and non-nullness when dispatching the receiver.
                bool receiver = instance && arguments.Count == 0;
                arguments.Add(reference);
                if (receiver && type.TypeKind == TypeKind.Interface) return;
                string check = $"(call {Runtime("ss_is")} {reference} {TypeId((INamedTypeSymbol)type)})";
                if (nullable) check = $"(i32.or (i32.eqz {reference}) {check})";
                body.AppendLine($"(if (i32.eqz {check}) (then unreachable))");
                return;
            }
            var scalar = Compiler.Scalar(type);
            var arg = Param(FunctionEmitter.Wasm(scalar));
            if (scalar == SpecialType.System_Boolean || FunctionEmitter.Narrow(scalar))
            {
                var (min, max) = FunctionEmitter.Bounds(scalar);
                body.AppendLine($"(if (i32.gt_u (i32.sub {arg} (i32.const {min})) (i32.const {(long)max - min})) (then unreachable))");
            }
            arguments.Add(arg);
        }

        if (instance) Argument(method.ContainingType, false);
        foreach (var p in method.Parameters) Argument(p.Type, p.NullableAnnotation == NullableAnnotation.Annotated);
        string output = "";
        if (result.IsReferenceType)
        {
            var handle = Param("i64", handle: true);
            body.AppendLine($"(if (call {Runtime("ss_root_get")} {handle}) (then unreachable))");
            if (ctor)
            {
                body.AppendLine($"(call {Runtime("ss_root_set")} {handle} (call {Runtime("ss_alloc")} {TypeId(method.ContainingType)}))");
                arguments.Insert(0, $"(call {Runtime("ss_root_get")} {handle})");
            }
            else
                body.Append($"(call {Runtime("ss_root_set")} {handle} ");
        }
        else if (!method.ReturnsVoid) output = $"(result {FunctionEmitter.Wasm(Compiler.Scalar(result))})";
        body.Append(Call(method, Compiler.Site(method), string.Join(' ', arguments), instance ? arguments[0] : null));
        if (!ctor && result.IsReferenceType) body.Append(')');

        entries.Add(name, new
        {
            method = method.ToDisplayString(), instance, constructor = ctor, handles,
            parameters = method.Parameters.Select(p => p.Type.ToDisplayString()),
            result = result.ToDisplayString(), rootResult = result.IsReferenceType
        });
        return $"(func (export \"{Escape(name)}\") {string.Join(' ', parameters)} {output} {string.Join(' ', locals)}\n{body})";
    }
}
