using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

namespace SynmerScript;

partial class FunctionEmitter
{
    string Invoke(IInvocationOperation op, string? destination)
    {
        var target = binding.Method(op.TargetMethod, op.ConstrainedToType);
        if (SymbolEqualityComparer.Default.Equals(target.ContainingType, compiler.MathF))
            return $"({module.MathInstruction(target, op.Syntax)} {Value(op.Arguments[0].Value)})";

        var setup = new StringBuilder();
        var receiver = CaptureReceiver(target, op.Instance, setup);
        var args = Arguments(op.Arguments, setup);
        return Call(target, op.Syntax, receiver, setup, args, op.IsVirtual, destination);
    }

    string CaptureReceiver(IMethodSymbol target, IOperation? receiver, StringBuilder setup)
    {
        if (receiver == null) return "";
        if (receiver is IConditionalAccessInstanceOperation) return Value(receiver);
        var temp = Temp("i32");
        bool reference = Closed(receiver.Type!).IsReferenceType;
        var value = reference || (!target.IsReadOnly && ReadonlyLocation(receiver))
            ? Value(receiver) : StorageAddress(receiver);
        setup.AppendLine($"(local.set {temp} {value})");
        // Dynamic dispatch checks the captured receiver after argument evaluation.
        return reference && !Compiler.HasVirtualSlot(target) && receiver.Syntax is not BaseExpressionSyntax
            ? NonNull(Get(temp)) : Get(temp);
    }

    string Call(IMethodSymbol target, SyntaxNode site, string receiver, StringBuilder setup, string[] args, bool dispatch,
        string? destination = null)
    {
        string dest = destination ?? (Aggregate(target.ReturnType) ? Allocate(target.ReturnType).Place : "");
        setup.Append(module.Call(target, site, $"{receiver} {dest} {string.Join(' ', args)}", dispatch ? receiver : null));
        if (target.ReturnsVoid || destination != null) return $"(block {setup})";
        return Block(Representation(target.ReturnType), $"{setup} {dest}");
    }

    // An override can supply just one accessor. Roslyn binds the property and checks accessibility.
    IMethodSymbol? Accessor(IPropertyReferenceOperation op, bool setter)
    {
        for (var property = op.Property; property != null; property = property.OverriddenProperty)
        {
            var method = setter ? property.SetMethod : property.GetMethod;
            if (method != null) return binding.Method(method, op.ConstrainedToType);
        }
        return null;
    }

    string PropertyGet(IPropertyReferenceOperation op, string? destination)
    {
        var getter = Accessor(op, setter: false)!;
        var setup = new StringBuilder();
        var receiver = CaptureReceiver(getter, op.Instance, setup);
        var args = Arguments(op.Arguments, setup);
        return Call(getter, op.Syntax, receiver, setup, args, op.Instance?.Syntax is not BaseExpressionSyntax, destination);
    }

    string PropertySet(IPropertyReferenceOperation property, IOperation op, IOperation? rhs)
    {
        var setter = Accessor(property, setter: true);
        bool dispatch = property.Instance?.Syntax is not BaseExpressionSyntax;
        var setup = new StringBuilder();
        // A constructor can write its own getter-only property. A compound read still dispatches virtually.
        var receiver = setter == null ? Get("$this") : CaptureReceiver(setter, property.Instance, setup);
        var args = Arguments(property.Arguments, setup);
        var type = Closed(property.Property.Type);
        var value = Temp(Representation(type));
        var slot = new Slot(type, value, Local: true);
        if (op is not ISimpleAssignmentOperation)
        {
            var getter = Accessor(property, setter: false)!;
            // The getter can modify its by-value index parameters. Preserve the originals for the setter.
            var inputs = args;
            foreach (var p in getter.Parameters)
            {
                if (p.RefKind != RefKind.None || !Aggregate(p.Type)) continue;
                if (inputs == args) inputs = (string[])args.Clone();
                inputs[p.Ordinal] = ReadAddress(p.Type, args[p.Ordinal]);
            }
            var read = Call(getter, property.Syntax, receiver, new(), inputs, dispatch);
            setup.AppendLine(Store(slot, read));
        }
        string write;
        if (setter == null)
            write = Store(BackingField(binding.Member(property.Property), type), Get(value));
        else
        {
            // A setter can mutate its by-value parameter. Keep the assignment result separate.
            var argument = Aggregate(type) ? ReadAddress(type, Get(value)) : Get(value);
            write = module.Call(setter, property.Syntax, $"{receiver} {string.Join(' ', args)} {argument}", dispatch ? receiver : null);
        }
        return Block(Representation(type), $"{setup} {Update(slot, op, rhs, write)}");
    }

    bool ReadonlyLocation(IOperation op) => op switch
    {
        IParameterReferenceOperation p => p.Parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter,
        IInstanceReferenceOperation => method.IsReadOnly,
        IFieldReferenceOperation { Field.IsReadOnly: true } field => !CanInitialize(field),
        IFieldReferenceOperation { Instance: { } receiver } =>
            Closed(receiver.Type!).IsValueType && ReadonlyLocation(receiver),
        IPropertyReferenceOperation p => p.Property.ReturnsByRefReadonly,
        IInlineArrayAccessOperation index => ReadonlyLocation(index.Instance),
        _ => false
    };

    // Only direct access through this qualifies, even if a local aliases the same object.
    bool CanInitialize(IFieldReferenceOperation field) =>
        (method.MethodKind == MethodKind.Constructor || method.IsInitOnly) &&
        field.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
        SymbolEqualityComparer.Default.Equals(field.Field.ContainingType, method.OriginalDefinition.ContainingType);

    string[] Arguments(IReadOnlyList<IArgumentOperation> arguments, StringBuilder setup)
    {
        // IOperation lists arguments in evaluation order, including implicit default arguments.
        var args = new string[arguments.Count];
        foreach (var arg in arguments)
        {
            var parameter = arg.Parameter!;
            bool byRef = parameter.RefKind != RefKind.None;
            var value = Argument(parameter, arg.Value);
            var temp = Temp(byRef ? "i32" : Representation(Closed(parameter.Type)));
            setup.AppendLine($"(local.set {temp} {value})");
            args[parameter.Ordinal] = Get(temp);
        }
        return args;
    }

    string Argument(IParameterSymbol parameter, IOperation value)
    {
        if (parameter.RefKind == RefKind.None) return Value(value);
        if (value is IDeclarationExpressionOperation declaration) value = declaration.Expression;
        if (value is IDiscardOperation) return Allocate(Closed(value.Type!)).Place;
        if (IsLocation(value) && !value.ConstantValue.HasValue)
            return Location(value).Place;
        return TemporaryAddress(Closed(value.Type!), Value(value));
    }

    // An implicit in argument may be an rvalue. Its storage lasts through the call.
    string TemporaryAddress(ITypeSymbol type, string value)
    {
        if (Aggregate(type)) return value;
        var slot = Allocate(type);
        return Block("i32", $"{Store(slot, value)} {slot.Place}");
    }

    string Create(IOperation op, IObjectOrCollectionInitializerOperation? initializer, string? destination)
    {
        var type = (INamedTypeSymbol)Closed(op.Type!);
        if (Scalar(type) != None) return Default(type);
        if (compiler.IsView(type)) throw Error(op.Syntax, "Construct views from inline arrays.");
        var setup = new StringBuilder();
        var creation = op as IObjectCreationOperation;
        var args = creation == null ? [] : Arguments(creation.Arguments, setup);
        string receiver;
        if (type.IsReferenceType)
        {
            var temp = Temp("i32");
            var storage = Protect(type, $"(call {module.Runtime("ss_alloc")} {module.TypeId(type)})");
            setup.AppendLine($"(local.set {temp} {storage})");
            receiver = Get(temp);
        }
        else
        {
            receiver = destination ?? Allocate(type).Place;
            setup.AppendLine(Zero(type, receiver));
        }
        // new T() acquires a concrete constructor only after substitution.
        var target = creation == null ? type.InstanceConstructors.Single(c => c.Parameters.Length == 0)
            : binding.Method(creation.Constructor!);
        if (type.IsReferenceType || !target.IsImplicitlyDeclared)
        {
            var constructor = module.MethodName(target, op.Syntax);
            setup.AppendLine($"(call {constructor} {receiver} {string.Join(' ', args)})");
        }

        if (initializer != null) Initialize(setup, receiver, initializer);
        return destination == null ? Block("i32", $"{setup} {receiver}") : setup.ToString();
    }

    string With(IWithOperation op, string? destination)
    {
        var type = Closed(op.Type!);
        if (!Aggregate(type) || compiler.IsView(type))
            throw Error(op.Syntax, "With expressions require a script struct.");
        var receiver = destination ?? Allocate(type).Place;
        var setup = new StringBuilder(Value(op.Operand, new(type, receiver)));
        Initialize(setup, receiver, op.Initializer);
        return destination == null ? Block("i32", $"{setup} {receiver}") : setup.ToString();
    }

    void Initialize(StringBuilder setup, string receiver, IObjectOrCollectionInitializerOperation initializer)
    {
        var outer = initializerReceiver;
        initializerReceiver = receiver;
        foreach (var assignment in initializer.Initializers)
        {
            if (assignment is not ISimpleAssignmentOperation init)
                throw Error(assignment.Syntax, "Expected a field or property assignment in object initializer.");
            setup.AppendLine($"(drop {Assign(init, init.Target, init.Value)})");
        }
        initializerReceiver = outer;
    }
}

partial class WasmModule
{
    public string MathInstruction(IMethodSymbol method, SyntaxNode site)
    {
        if (method.IsStatic && method.Parameters is [{ Type.SpecialType: System_Single }] &&
            method.ReturnType.SpecialType == System_Single)
        {
            string? code = method.Name switch
            {
                "Sqrt" => "f32.sqrt", "Abs" => "f32.abs", "Floor" => "f32.floor", "Ceiling" => "f32.ceil",
                "Truncate" => "f32.trunc", "Round" => "f32.nearest",
                "Sin" => $"call {Runtime("sinf")}", "Cos" => $"call {Runtime("cosf")}", _ => null
            };
            if (code != null) return code;
        }
        throw Compiler.Error(site, $"Unsupported method '{method}'.");
    }
}
