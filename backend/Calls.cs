using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

namespace SynmerScript;

partial class FunctionEmitter
{
    string Invoke(IInvocationOperation op)
    {
        var target = binding.Method(op.TargetMethod);
        if (SymbolEqualityComparer.Default.Equals(target.ContainingType, compiler.MathF))
            return MathIntrinsic(op);

        var setup = new StringBuilder();
        var receiver = CaptureReceiver(target, op.Instance, setup);
        var args = Arguments(op.Arguments, setup);
        return Call(target, op.Syntax, receiver, setup, args, op.IsVirtual);
    }

    string CaptureReceiver(IMethodSymbol target, IOperation? receiver, StringBuilder setup)
    {
        if (receiver == null) return "";
        var temp = Temp("i32");
        bool reference = Closed(receiver.Type!).IsReferenceType;
        var value = reference || (!target.IsReadOnly && ReadonlyLocation(receiver))
            ? Value(receiver) : StorageAddress(receiver);
        setup.AppendLine($"(local.set {temp} {value})");
        // Dynamic dispatch checks the captured receiver after argument evaluation.
        return reference && !WasmModule.Virtual(target) && receiver.Syntax is not BaseExpressionSyntax
            ? NonNull(Get(temp)) : Get(temp);
    }

    string Call(IMethodSymbol target, SyntaxNode site, string receiver, StringBuilder setup, string[] args, bool dispatch)
    {
        string dest = Aggregate(target.ReturnType) ? Allocate(target.ReturnType).Place : "";
        setup.Append(module.Call(target, site, $"{receiver} {dest} {string.Join(' ', args)}", dispatch ? receiver : null));
        return target.ReturnsVoid ? $"(block {setup})" : Block(Representation(target.ReturnType), $"{setup} {dest}");
    }

    // An override can supply just one accessor. Roslyn binds the property and checks accessibility.
    IMethodSymbol Accessor(IPropertySymbol property, bool setter)
    {
        while (true)
        {
            var method = setter ? property.SetMethod : property.GetMethod;
            if (method != null) return binding.Method(method);
            property = property.OverriddenProperty!;
        }
    }

    string PropertyGet(IPropertyReferenceOperation op)
    {
        var getter = Accessor(op.Property, setter: false);
        var setup = new StringBuilder();
        var receiver = CaptureReceiver(getter, op.Instance, setup);
        var args = Arguments(op.Arguments, setup);
        return Call(getter, op.Syntax, receiver, setup, args, op.Instance?.Syntax is not BaseExpressionSyntax);
    }

    string PropertySet(IPropertyReferenceOperation property, IOperation op, IOperation? rhs)
    {
        var setter = Accessor(property.Property, setter: true);
        bool dispatch = property.Instance?.Syntax is not BaseExpressionSyntax;
        var setup = new StringBuilder();
        var receiver = CaptureReceiver(setter, property.Instance, setup);
        var args = Arguments(property.Arguments, setup);
        var type = Closed(property.Property.Type);
        var value = Temp(Representation(type));
        var slot = new Slot(type, value, Local: true);
        if (op is not ISimpleAssignmentOperation)
        {
            var getter = Accessor(property.Property, setter: false);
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
        // A setter can mutate its by-value parameter. Keep the assignment result separate.
        var argument = Aggregate(type) ? ReadAddress(type, Get(value)) : Get(value);
        var write = module.Call(setter, property.Syntax, $"{receiver} {string.Join(' ', args)} {argument}", dispatch ? receiver : null);
        return Block(Representation(type), $"{setup} {Update(slot, op, rhs, write)}");
    }

    bool ReadonlyLocation(IOperation op) => op switch
    {
        IParameterReferenceOperation p => p.Parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter,
        IInstanceReferenceOperation => method.IsReadOnly,
        IFieldReferenceOperation f => (f.Field.IsReadOnly && method.MethodKind != MethodKind.Constructor) ||
            f.Instance is { } receiver && Closed(receiver.Type!).IsValueType && ReadonlyLocation(receiver),
        IPropertyReferenceOperation p => p.Property.ReturnsByRefReadonly,
        IInlineArrayAccessOperation index => ReadonlyLocation(index.Instance),
        _ => false
    };

    string MathIntrinsic(IInvocationOperation op)
    {
        var m = op.TargetMethod;
        if (m.IsStatic && m.Parameters.Length == 1 && m.ReturnType.SpecialType == System_Single &&
            m.Parameters[0].Type.SpecialType == System_Single)
        {
            string? code = m.Name switch
            {
                "Sqrt" => "sqrt", "Abs" => "abs", "Floor" => "floor", "Ceiling" => "ceil",
                "Truncate" => "trunc", "Round" => "nearest", _ => null
            };
            if (code != null) return $"(f32.{code} {Value(op.Arguments[0].Value)})";
            if (m.Name is "Sin" or "Cos")
                return $"(call {module.Runtime(m.Name == "Sin" ? "sinf" : "cosf")} {Value(op.Arguments[0].Value)})";
        }
        throw Error(op.Syntax, $"Unsupported method '{m}'.");
    }

    string[] Arguments(IReadOnlyList<IArgumentOperation> arguments, StringBuilder setup)
    {
        // IOperation lists arguments in evaluation order, including implicit default arguments.
        var args = new string[arguments.Count];
        foreach (var arg in arguments)
        {
            var parameter = arg.Parameter!;
            bool byRef = parameter.RefKind != RefKind.None;
            var value = byRef ? ArgumentAddress(arg.Value) : Value(arg.Value);
            var temp = Temp(byRef ? "i32" : Representation(Closed(parameter.Type)));
            setup.AppendLine($"(local.set {temp} {value})");
            args[parameter.Ordinal] = Get(temp);
        }
        return args;
    }

    string ArgumentAddress(IOperation value)
    {
        if (value is IDeclarationExpressionOperation declaration)
        {
            value = declaration.Expression;
            if (value is ILocalReferenceOperation local)
                Declare(local.Local, value.Syntax, null);
        }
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

    string Create(IOperation op, IObjectOrCollectionInitializerOperation? initializer)
    {
        var type = (INamedTypeSymbol)Closed(op.Type!);
        if (Scalar(type) != None) return Default(type);
        if (compiler.IsView(type)) throw Error(op.Syntax, "Construct views from inline arrays.");
        var setup = new StringBuilder();
        var creation = op as IObjectCreationOperation;
        var args = creation == null ? [] : Arguments(creation.Arguments, setup);
        var temp = Temp("i32");
        var receiver = Get(temp);
        var storage = type.IsReferenceType
            ? Protect(type, $"(call {module.Runtime("ss_alloc")} {module.TypeId(type)})")
            : Default(type);
        setup.AppendLine($"(local.set {temp} {storage})");
        // new T() acquires a concrete constructor only after substitution.
        var target = creation == null ? type.InstanceConstructors.Single(c => c.Parameters.Length == 0)
            : binding.Method(creation.Constructor!);
        if (type.IsReferenceType || !target.IsImplicitlyDeclared)
        {
            var constructor = module.MethodName(target, op.Syntax);
            setup.AppendLine($"(call {constructor} {receiver} {string.Join(' ', args)})");
        }

        if (initializer != null) Initialize(setup, receiver, initializer);
        return Block("i32", $"{setup} {receiver}");
    }

    string With(IWithOperation op)
    {
        var type = Closed(op.Type!);
        if (!Aggregate(type) || compiler.IsView(type))
            throw Error(op.Syntax, "With expressions require a script struct.");
        // Value produces an independent struct copy before any initializer is evaluated.
        var temp = Temp("i32");
        var setup = new StringBuilder($"(local.set {temp} {Value(op.Operand)})");
        Initialize(setup, Get(temp), op.Initializer);
        return Block("i32", $"{setup} {Get(temp)}");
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
