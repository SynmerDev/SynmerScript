using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;

namespace SynmerScript;

partial class FunctionEmitter
{
    readonly Dictionary<ILocalSymbol, Slot> cellRoots = new(SymbolEqualityComparer.Default);
    string thisReceiver = Get("$this");

    ITypeSymbol ObjectType => compiler.Compilation.GetSpecialType(SpecialType.System_Object);
    string ProtectObject(string value) => Protect(ObjectType, value);

    // A capture owns a heap cell for each dynamic declaration. The enclosing
    // frame and all escaping closures use the same cell as the variable's address.
    Slot DeclareCell(ITypeSymbol type, out Slot root)
    {
        root = Allocate(ObjectType, temporary: false);
        return new(type, Read(root));
    }

    string NewCell(Slot root, ITypeSymbol type) =>
        Store(root, $"(call {module.Runtime("ss_alloc")} {module.Cell(type)})");

    string EnterLocals(ImmutableArray<ILocalSymbol> locals)
    {
        if (cellRoots.Count == 0 || locals.IsEmpty) return "";
        var code = new StringBuilder();
        foreach (var local in locals)
            if (cellRoots.TryGetValue(local, out var root))
                code.AppendLine(NewCell(root, variables[local].Type));
        return code.ToString();
    }

    void BindVariables(StringBuilder code)
    {
        int offset = 0;
        foreach (var capture in function.Captures)
        {
            var address = function.Captures.Count == 1 ? Get("$this") : $"(i32.load offset={offset} {Get("$this")})";
            if (capture is INamedTypeSymbol) thisReceiver = address;
            else
            {
                var type = capture is ILocalSymbol local ? local.Type : ((IParameterSymbol)capture).Type;
                variables.Add(capture, new(Closed(type), address));
            }
            offset += 4;
        }
        var parameters = (function.Lambda ?? method.OriginalDefinition).Parameters;
        StringBuilder? cells = null;
        foreach (var p in method.Parameters)
        {
            var parameter = parameters[p.Ordinal];
            var name = "$p" + p.Ordinal;
            Slot slot;
            if (compiler.Captured(parameter))
            {
                // A conversion may receive a fresh reference directly from an operator.
                // Root every incoming reference before allocating any parameter cells.
                slot = DeclareCell(p.Type, out var root);
                if (p.Type.IsReferenceType) code.AppendLine(Store(root, Get(name)));
                cells ??= new StringBuilder();
                cells.AppendLine(NewCell(root, p.Type));
                cells.AppendLine(Store(slot, Get(name)));
            }
            else if (p.RefKind != RefKind.None || Aggregate(p.Type)) slot = new(p.Type, Get(name));
            else if (p.Type.IsReferenceType || compiler.NeedsAddress(parameter))
            {
                slot = Allocate(p.Type, temporary: false);
                code.AppendLine(Store(slot, Get(name)));
            }
            else slot = new(p.Type, name, Local: true);
            variables.Add(parameter, slot);
        }
        code.Append(cells);
    }

    string CaptureEnvironment(ScriptMethod lambda, StringBuilder setup)
    {
        string Address(ISymbol symbol) => symbol is INamedTypeSymbol ? thisReceiver : variables[symbol].Place;
        int count = lambda.Captures.Count;
        if (count == 0) return I32(0);
        if (count == 1) return Address(lambda.Captures.First());

        var environment = Temp("i32");
        var allocation = $"(call {module.Runtime("ss_alloc")} {module.EnvironmentType(count)})";
        var root = ProtectObject(allocation);
        setup.AppendLine($"(local.set {environment} {root})");
        int offset = 0;
        foreach (var capture in lambda.Captures)
        {
            setup.AppendLine($"(i32.store offset={offset} {Get(environment)} {Address(capture)})");
            offset += 4;
        }
        return Get(environment);
    }
}
