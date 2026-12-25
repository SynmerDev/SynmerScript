using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SynmerScript;

partial class WasmModule
{
    sealed record Callback(string? Method, string Signature, string Function, string? Source);
    readonly List<Callback> callbacks = [];
    readonly Dictionary<string, string> dispatchKeys = [];
    readonly Dictionary<string, string> callbackIndices = [];
    readonly Dictionary<IMethodSymbol, string> invokers = new(SymbolEqualityComparer.Default);
    readonly StringBuilder helpers = new();
    readonly Dictionary<ITypeSymbol, string> cells = new(SymbolEqualityComparer.Default);
    readonly Dictionary<int, string> environments = [];

    string ClosureType(TypeLayout layout)
    {
        int id = types.Count + 1;
        string name = $"<closure>{id}";
        types.Add(new(id, name, name, "closure", null, layout, null, null));
        return Global(Compiler.Compilation.AssemblyName!, $"type_{id}");
    }

    public string Cell(ITypeSymbol type)
    {
        if (cells.TryGetValue(type, out var id)) return id;
        var layouts = Compiler.Layouts;
        return cells[type] = ClosureType(new(layouts.SizeOf(type), layouts.AlignmentOf(type), layouts.ReferencesOf(type), []));
    }

    public string EnvironmentType(int count)
    {
        if (environments.TryGetValue(count, out var id)) return id;
        return environments[count] = ClosureType(new(count * 4, 4, Enumerable.Range(0, count).Select(i => 4 * i).ToArray(), []));
    }

    string DelegateInvoker(IMethodSymbol invoke)
    {
        if (invokers.TryGetValue(invoke, out var id)) return id;
        id = "$invoke" + invokers.Count;
        invokers.Add(invoke, id);
        var function = new ScriptMethod(id, new(invoke.ContainingType), null, null, null);
        helpers.AppendLine(new FunctionEmitter(this, invoke, function).Emit());
        return id;
    }

    static string CallbackKey(IMethodSymbol method, bool boundExtension = false) =>
        $"{Compiler.TypeKey(method.ContainingType)}::{Compiler.MethodKey(method)}:{boundExtension}";

    // An imported implementation can be re-exported under a local name. Its
    // method identity must also survive independent generic specializations.
    string ExportImplementation(IMethodSymbol method, SyntaxNode site)
    {
        var export = ExportFunction(MethodName(method, site));
        if (!dispatchKeys.ContainsKey(export)) dispatchKeys.Add(export, CallbackKey(method));
        return export;
    }

    string RegisterCallback(string id, IMethodSymbol invoke, string? key, IMethodSymbol? direct = null)
    {
        var index = Global(Compiler.Compilation.AssemblyName!, $"callback_{callbacks.Count}");
        var signature = FunctionEmitter.Signature(invoke, names: false);
        callbacks.Add(direct != null && imports.TryGetValue(direct, out var import)
            ? new(key, signature, import.Name, import.Source)
            : new(key, signature, ExportFunction(id), null));
        callbackIndices.Add(id, index);
        return index;
    }

    public string LambdaTarget(ScriptMethod lambda, IMethodSymbol invoke)
    {
        if (callbackIndices.TryGetValue(lambda.Id, out var index)) return index;
        helpers.AppendLine(new FunctionEmitter(this, invoke, lambda).Emit());
        return RegisterCallback(lambda.Id, invoke, null);
    }

    public string MethodTarget(IMethodSymbol method, SyntaxNode site, IMethodSymbol invoke, bool boundExtension)
    {
        var math = MathCode(method, site);
        var target = math == null ? MethodName(method, site) : "$math" + math;
        var id = !method.IsStatic ? target : (boundExtension ? "$bound" : "$static") + target;
        if (callbackIndices.TryGetValue(id, out var index)) return index;
        // Every table entry takes a target first, even for a static method.
        if (method.IsStatic)
        {
            var args = invoke.Parameters.Select(p => $"(local.get $p{p.Ordinal})").ToArray();
            string body;
            if (math != null)
                body = MathCall(method, math, "(local.get $dest)", args);
            else
            {
                string dest = FunctionEmitter.Aggregate(invoke.ReturnType) ? " (local.get $dest)" : "";
                string receiver = boundExtension ? " (local.get $this)" : "";
                body = $"(call {target}{dest}{receiver} {string.Join(' ', args)})";
            }
            helpers.AppendLine($"(func {id} {FunctionEmitter.Signature(invoke)} {body})");
        }
        return RegisterCallback(id, invoke, CallbackKey(method, boundExtension), method.IsStatic ? null : method);
    }

    public string VirtualTarget(IMethodSymbol method, SyntaxNode site, string receiver)
    {
        var slot = VirtualIndex(method, VirtualEntry(method, site).Slot, receiver);
        var map = Global(Compiler.Compilation.AssemblyName!, "callback_slots");
        return $"(i32.load (i32.add {map} (i32.shl {slot} (i32.const 2))))";
    }
}

partial class FunctionEmitter
{
    string InvokeList()
    {
        // The caller roots the original list and argument snapshot for the entire call.
        var node = Get("$this");
        var args = new StringBuilder($"(i32.load {node})");
        if (Aggregate(method.ReturnType)) args.Append(" (local.get $dest)");
        foreach (var p in method.Parameters)
        {
            var value = Get("$p" + p.Ordinal);
            if (p.RefKind == RefKind.None && Aggregate(p.Type)) value = ReadAddress(p.Type, value);
            args.Append(' ').Append(value);
        }
        var call = module.Indirect(Signature(method, names: false), args.ToString(), $"(i32.load offset=4 {node})");
        if (!method.ReturnsVoid && !Aggregate(method.ReturnType)) call = $"(local.set $result {call})";
        return $"""
            (loop $handlers
              {call}
              (br_if $handlers (local.tee $this (i32.load offset=8 {node}))))
            """;
    }

    string CreateDelegate(IDelegateCreationOperation op, INamedTypeSymbol type)
    {
        var invoke = type.DelegateInvokeMethod!;
        var setup = new StringBuilder();
        string receiver, index;
        if (op.Target is IAnonymousFunctionOperation lambda)
        {
            var nested = scope.Lambdas[lambda];
            receiver = CaptureEnvironment(nested, setup);
            index = module.LambdaTarget(nested, invoke);
        }
        else
        {
            var group = op.Target as IMethodReferenceOperation;
            var instance = group == null ? op.Target : group.Instance;
            var target = group == null ? ((INamedTypeSymbol)Closed(instance!.Type!)).DelegateInvokeMethod!
                : binding.Method(group.Method, group.ConstrainedToType);
            // Method group compatibility includes implicit reference conversions
            // at the argument and return boundaries, even for virtual targets.
            bool boundExtension = target.IsStatic && instance != null;
            compiler.CheckDelegateVariance(target.ReturnType, invoke.ReturnType, op.Syntax);
            int first = boundExtension ? 1 : 0;
            foreach (var parameter in invoke.Parameters)
                compiler.CheckDelegateVariance(parameter.Type, target.Parameters[first + parameter.Ordinal].Type, op.Syntax);
            receiver = I32(0);
            if (instance != null)
            {
                var temp = Temp("i32");
                var owner = Closed(instance.Type!);
                if (boundExtension) compiler.CheckDelegateVariance(owner, target.Parameters[0].Type, op.Syntax);
                if (owner.IsValueType)
                {
                    if (!Aggregate(owner) || compiler.IsView(owner) || target.IsStatic)
                        throw Error(op.Syntax, "Delegate receivers cannot borrow value storage.");
                    // Binding a struct method snapshots the value once. Subsequent
                    // invocations mutate the same private copy.
                    var allocation = $"(call {module.Runtime("ss_alloc")} {module.Cell(owner)})";
                    setup.AppendLine($"(local.set {temp} {ProtectObject(allocation)})");
                    setup.AppendLine(Value(instance, new(owner, Get(temp))));
                }
                else
                {
                    var value = Value(instance);
                    setup.AppendLine($"(local.set {temp} {(target.IsStatic ? value : NonNull(value))})");
                }
                receiver = Get(temp);
            }
            index = Compiler.HasVirtualSlot(target) && instance?.Syntax is not BaseExpressionSyntax
                ? module.VirtualTarget(target, op.Syntax, receiver)
                : module.MethodTarget(target, op.Syntax, invoke, boundExtension);
        }
        var node = Temp("i32");
        return Block("i32", $"""
            {setup}
            (local.set {node} (call {module.Runtime("ss_alloc")} {module.TypeId(type)}))
            (i32.store {Get(node)} {receiver})
            (i32.store offset=4 {Get(node)} {index})
            {Get(node)}
            """);
    }

    string DelegateOperation(BinaryOperatorKind kind, string left, string right)
    {
        var name = kind switch
        {
            BinaryOperatorKind.Add => "ss_delegate_combine",
            BinaryOperatorKind.Subtract => "ss_delegate_remove",
            _ => "ss_delegate_equal"
        };
        var call = $"(call {module.Runtime(name)} {left} {right})";
        return kind == BinaryOperatorKind.NotEquals ? $"(i32.eqz {call})" : call;
    }

    string EventAssignment(IEventAssignmentOperation op)
    {
        var ev = (IEventReferenceOperation)op.EventReference;
        var accessor = binding.Method((op.Adds ? ev.Event.AddMethod : ev.Event.RemoveMethod)!, ev.ConstrainedToType);
        var setup = new StringBuilder();
        var receiver = CaptureReceiver(accessor, ev.Instance, setup);
        var handler = Temp("i32");
        setup.AppendLine($"(local.set {handler} {Value(op.HandlerValue)})");
        return Call(accessor, op.Syntax, receiver, setup, [Get(handler)], ev.Instance?.Syntax is not BaseExpressionSyntax);
    }
}
