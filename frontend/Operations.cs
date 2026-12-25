using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

namespace SynmerScript;

internal readonly record struct ScriptLocal(ILocalSymbol Symbol, ITypeSymbol Type, SyntaxNode Site);

internal abstract record ScriptScope
{
    public List<ScriptLocal> Locals { get; } = [];
    public Dictionary<IAnonymousFunctionOperation, ScriptMethod> Lambdas { get; } = [];
}

internal sealed record ScriptMethod(string Id, Substitution Binding, IBlockOperation? Body,
    IMethodSymbol? Constructor, IInvocationOperation? Initializer, IMethodSymbol? Lambda = null) : ScriptScope
{
    public HashSet<ISymbol> Captures { get; } = new(SymbolEqualityComparer.Default);
    public FieldInitializers? FieldInitializers { get; set; }
}

internal sealed record FieldInitializers : ScriptScope
{
    public List<(ISymbol, ISymbolInitializerOperation)> Fields { get; } = [];
}

partial class Compiler
{
    ScriptMethod BindMethod(IMethodSymbol method)
    {
        CheckMethod(method);
        var type = method.ContainingType;
        var binding = new Substitution(type, method);
        IBlockOperation? body = null;
        IInvocationOperation? initializer = null;
        IMethodSymbol? constructor = null;
        if (!method.IsImplicitlyDeclared && !method.IsAbstract)
        {
            var syntax = Site(method);
            var operation = Model(syntax).GetOperation(syntax);
            body = operation switch
            {
                IMethodBodyBaseOperation definition => definition.BlockBody ?? definition.ExpressionBody,
                IBlockOperation expression => expression,
                null when syntax is AccessorDeclarationSyntax { Body: null, ExpressionBody: null } => null,
                _ => throw Error(syntax, "Expected a method or accessor body.")
            };
            // The caller already zeroed a struct. An implicit this() still runs field initializers.
            if (operation is IConstructorBodyOperation
                { Initializer: IExpressionStatementOperation { Operation: IInvocationOperation call } } &&
                call.TargetMethod.ContainingType.SpecialType != System_Object &&
                !(type.IsValueType && call.TargetMethod.IsImplicitlyDeclared))
            {
                initializer = call;
                constructor = binding.Method(call.TargetMethod);
            }
        }
        else if (method.MethodKind == MethodKind.Constructor && BaseClass(type) is { } parent)
        {
            // A synthesized constructor has no operation tree. Its base call still
            // needs the closed signature, including omitted optional arguments.
            var compilation = Model(Site(type)).Compilation;
            constructor = parent.InstanceConstructors
                .Where(c => c.Parameters.All(p => p.IsOptional) && compilation.IsSymbolAccessibleWithin(c, type))
                .MinBy(c => c.Parameters.Length)!;
        }
        return new("$f" + Methods.Count, binding, body, constructor, initializer);
    }

    // These are properties of the open body. Specialization changes types and
    // dispatch targets, but preserves the selected overloads and parameter modes.
    readonly HashSet<ISymbol> addressTaken = new(SymbolEqualityComparer.Default);
    readonly HashSet<ISymbol> captured = new(SymbolEqualityComparer.Default);
    int lambdaCount;
    readonly Dictionary<SyntaxNode, (ITypeSymbol, CommonConversion)> iterations = [];
    readonly Dictionary<SyntaxNode, (IMethodSymbol, CommonConversion)> truthOperators = [];
    readonly Dictionary<SyntaxNode, (ITypeSymbol, ITypeSymbol)> compoundTypes = [];
    readonly Dictionary<SyntaxNode, (ITypeSymbol, CommonConversion, CommonConversion)> increments = [];

    public bool NeedsAddress(ISymbol variable) => addressTaken.Contains(variable);
    public bool Captured(ISymbol variable) => captured.Contains(variable);

    void Borrow(IParameterSymbol? parameter, IOperation operand)
    {
        if (parameter == null || parameter.RefKind == RefKind.None) return;
        if (operand is IDeclarationExpressionOperation declaration) operand = declaration.Expression;
        if (operand is ILocalReferenceOperation local) addressTaken.Add(local.Local);
        if (operand is IParameterReferenceOperation param) addressTaken.Add(param.Parameter);
    }

    // Roslyn exposes the storage of a field-like event through the event symbol.
    public static IEnumerable<ISymbol> StorageFields(INamedTypeSymbol type) =>
        type.GetMembers().Where(member => member is IFieldSymbol { IsConst: false } or
            IEventSymbol { IsAbstract: false, AddMethod.IsImplicitlyDeclared: true });

    public static ITypeSymbol StorageType(ISymbol field) =>
        Substitution.RuntimeType(field is IFieldSymbol f ? f.Type : ((IEventSymbol)field).Type);

    public ISymbolInitializerOperation? FieldInitializer(ISymbol field)
    {
        var initializer = Site(field) switch
        {
            VariableDeclaratorSyntax variable => variable.Initializer,
            PropertyDeclarationSyntax property => property.Initializer,
            _ => null
        };
        return initializer == null ? null : (ISymbolInitializerOperation)Model(initializer).GetOperation(initializer)!;
    }

    // All constructors that run instance initializers emit the same analyzed
    // expressions in source order, including a synthesized default constructor.
    FieldInitializers InstanceInitializers(INamedTypeSymbol type)
    {
        var result = new FieldInitializers();
        foreach (var field in StorageFields(type))
            if (!field.IsStatic && FieldInitializer(field) is { } initializer)
                result.Fields.Add((field, initializer));
        return result;
    }

    // An anonymous function has its own parameters, locals and return path.
    static IEnumerable<IOperation> ScopeOperations(IOperation body)
    {
        var pending = new Stack<IOperation>();
        pending.Push(body);
        while (pending.TryPop(out var op))
        {
            yield return op;
            if (op is IAnonymousFunctionOperation) continue;
            foreach (var child in op.ChildOperations.Reverse()) pending.Push(child);
        }
    }

    void Analyze(IOperation body, Substitution binding, ScriptScope? scope,
        Action<ITypeSymbol?> use, Action<IMethodSymbol> call)
    {
        void Capture(ISymbol variable)
        {
            if (scope is not ScriptMethod { Lambda: { } lambda } function ||
                SymbolEqualityComparer.Default.Equals(lambda, variable.ContainingSymbol)) return;
            function.Captures.Add(variable);
            if (variable is not INamedTypeSymbol) captured.Add(variable);
        }

        void Operator(IMethodSymbol method, ITypeSymbol? constrainedTo, IOperation? left = null, IOperation? right = null)
        {
            call(binding.Method(method, constrainedTo));
            if (left != null) Borrow(method.Parameters[0], left);
            if (right != null) Borrow(method.Parameters[1], right);
        }

        void Conversion(CommonConversion conversion, IOperation? input = null)
        {
            if (conversion.MethodSymbol is { } method) Operator(method, conversion.ConstrainedToType, input);
        }

        void UseTest(ITypeSymbol? input, ITypeSymbol target)
        {
            var type = binding.Type(target);
            if (type.TypeKind != TypeKind.Interface || input == null || !binding.Type(input).IsValueType)
                use(type);
        }

        ITypeSymbol? patternInput = null;
        foreach (var op in ScopeOperations(body))
        {
            // Declarations belong to the source scope even when specialization
            // eliminates the expression that would have assigned their value.
            var local = op switch
            {
                IVariableDeclaratorOperation variable => variable.Symbol,
                ILocalReferenceOperation { IsDeclaration: true } reference => reference.Local,
                IDeclarationPatternOperation declaration => declaration.DeclaredSymbol as ILocalSymbol,
                IRecursivePatternOperation recursive => recursive.DeclaredSymbol as ILocalSymbol,
                _ => null
            };
            if (local != null)
            {
                var type = binding.Type(local.Type);
                use(type);
                if (!local.IsConst) scope?.Locals.Add(new(local, type, op.Syntax));
                continue;
            }
            if (op.Type != null) use(binding.Type(op.Type));
            // Preorder visits the whole logical pattern before its parts. A narrowed
            // right operand of "and" still tests the original value in Match.
            if (op is IPatternOperation root && root.Parent is not IPatternOperation)
                patternInput = root.InputType;
            switch (op)
            {
                case IAnonymousFunctionOperation lambda:
                    if (lambda.Symbol.IsAsync || lambda.Symbol.RefKind != RefKind.None)
                        throw Error(op.Syntax, "Async and ref-returning anonymous functions are unsupported.");
                    if (scope == null) break;
                    var nested = new ScriptMethod("$lambda" + lambdaCount++, binding, lambda.Body, null, null, lambda.Symbol);
                    scope.Lambdas.Add(lambda, nested);
                    Analyze(lambda.Body, binding, nested, use, call);
                    // A nested closure can outlive every intermediate invocation.
                    foreach (var variable in nested.Captures) Capture(variable);
                    break;
                case ILocalReferenceOperation { Local.IsConst: false } reference:
                    Capture(reference.Local);
                    break;
                case IParameterReferenceOperation parameter:
                    Capture(parameter.Parameter);
                    break;
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
                    when scope is ScriptMethod { Lambda: { } owner }:
                    Capture(owner.ContainingType);
                    break;
                case IMethodReferenceOperation target:
                    call(binding.Method(target.Method, target.ConstrainedToType));
                    break;
                case IEventAssignmentOperation { EventReference: IEventReferenceOperation ev } assignment:
                    call(binding.Method((assignment.Adds ? ev.Event.AddMethod : ev.Event.RemoveMethod)!, ev.ConstrainedToType));
                    break;
                case IArgumentOperation arg: Borrow(arg.Parameter, arg.Value); break;
                case IInvocationOperation invocation:
                    call(binding.Method(invocation.TargetMethod, invocation.ConstrainedToType));
                    break;
                case IConversionOperation { OperatorMethod: { } convert } c when !IsView(c.Type):
                    Operator(convert, c.ConstrainedToType, c.Operand);
                    break;
                case IUnaryOperation { OperatorMethod: { } unary } u:
                    Operator(unary, u.ConstrainedToType, u.Operand);
                    break;
                case IBinaryOperation { OperatorMethod: { } binary } b:
                    Operator(binary, b.ConstrainedToType, b.LeftOperand, b.RightOperand);
                    if (b.OperatorKind is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
                    {
                        var (test, conversion) = TruthOperator(b);
                        Operator(test, b.ConstrainedToType);
                        Conversion(conversion);
                    }
                    break;
                case ICompoundAssignmentOperation update:
                    Conversion(update.InConversion, update.Target);
                    if (update.OperatorMethod is { } compound)
                        Operator(compound, update.ConstrainedToType,
                            update.InConversion.IsIdentity ? update.Target : null, update.Value);
                    Conversion(update.OutConversion);
                    break;
                case IIncrementOrDecrementOperation inc:
                    if (inc.OperatorMethod == null && Scalar(binding.Type(inc.Target.Type!)) != SpecialType.None) break;
                    var source = inc.IsPostfix ? null : inc.Target;
                    var (_, read, write) = IncrementConversions(inc);
                    Conversion(read, source);
                    if (inc.OperatorMethod is { } increment)
                        Operator(increment, inc.ConstrainedToType, read.IsIdentity ? source : null);
                    Conversion(write);
                    break;
                case ICoalesceOperation coalesce: Conversion(coalesce.ValueConversion); break;
                case IForEachLoopOperation loop when loop.Syntax is ForEachStatementSyntax:
                    var (element, elementConversion) = Iteration(loop);
                    use(binding.Type(element));
                    Conversion(elementConversion);
                    break;
                case IObjectCreationOperation { Constructor: { } ctor }:
                    if (!ctor.IsImplicitlyDeclared) call(binding.Method(ctor));
                    break;
                case IPropertyReferenceOperation property:
                    if (property.Property.GetMethod is { } getter) call(binding.Method(getter, property.ConstrainedToType));
                    if (property.Property.SetMethod is { } setter) call(binding.Method(setter, property.ConstrainedToType));
                    break;
                case IMemberReferenceOperation member: use(binding.Type(member.Member.ContainingType)); break;
                case IIsTypeOperation test: UseTest(test.ValueOperand.Type, test.TypeOperand); break;
                case ITypePatternOperation pattern: UseTest(patternInput, pattern.MatchedType); break;
                case IRecursivePatternOperation pattern: UseTest(patternInput, pattern.MatchedType); break;
                case IDeclarationPatternOperation { MatchedType: { } match }: UseTest(patternInput, match); break;
            }
        }
    }

    // Tuple operations expose the converted types but omit the individual operators.
    // Bind typed placeholders at the original site to retain constraints and checked context.
    static ExpressionSyntax TupleOperand(ITypeSymbol type) => SyntaxFactory.DefaultExpression(
        SyntaxFactory.ParseTypeName(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));

    public CommonConversion TupleConversion(ITypeSymbol from, ITypeSymbol to, SyntaxNode site, bool explicitCast)
    {
        var model = Model(site);
        return explicitCast
            ? model.ClassifyConversion(site.SpanStart, TupleOperand(from), to, isExplicitInSource: true).ToCommonConversion()
            : model.Compilation.ClassifyCommonConversion(from, to);
    }

    public IBinaryOperation? TupleComparison(ITupleBinaryOperation op, ITypeSymbol left, ITypeSymbol right)
    {
        var model = Model(op.Syntax);
        var kind = op.OperatorKind == BinaryOperatorKind.Equals ? SyntaxKind.EqualsExpression : SyntaxKind.NotEqualsExpression;
        var comparison = SyntaxFactory.BinaryExpression(kind, TupleOperand(left), TupleOperand(right));
        int position = op.Syntax.SpanStart;
        var statement = SyntaxFactory.ReturnStatement(comparison);
        if (model.TryGetSpeculativeSemanticModel(position, statement, out var body))
            return body.GetOperation(statement.Expression!) as IBinaryOperation;
        var initializer = SyntaxFactory.EqualsValueClause(comparison);
        return model.TryGetSpeculativeSemanticModel(position, initializer, out var field)
            ? field.GetOperation(initializer.Value) as IBinaryOperation : null;
    }

    // Roslyn supplies these implicit operations outside the ordinary operand tree.
    // Resolve them once in the defining compilation, including for published source.
    public (ITypeSymbol Element, CommonConversion Conversion) Iteration(IForEachLoopOperation loop)
    {
        if (iterations.TryGetValue(loop.Syntax, out var known)) return known;
        var info = Model(loop.Syntax).GetForEachStatementInfo((ForEachStatementSyntax)loop.Syntax);
        return iterations[loop.Syntax] = (info.ElementType!, info.ElementConversion.ToCommonConversion());
    }

    public (IMethodSymbol Method, CommonConversion Conversion) TruthOperator(IBinaryOperation op)
    {
        if (truthOperators.TryGetValue(op.Syntax, out var known)) return known;
        var method = op.OperatorMethod!;
        var name = op.OperatorKind == BinaryOperatorKind.ConditionalAnd ? "op_False" : "op_True";
        var compilation = Model(op.Syntax).Compilation;
        for (var owner = method.ContainingType; owner != null; owner = BaseClass(owner))
        foreach (var member in owner.GetMembers(name))
        {
            if (member is not IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator } candidate) continue;
            var conversion = compilation.ClassifyConversion(method.Parameters[0].Type, candidate.Parameters[0].Type);
            if (conversion.IsImplicit)
                return truthOperators[op.Syntax] = (candidate, conversion.ToCommonConversion());
        }
        throw Error(op.Syntax, $"Missing truth operator '{name}' for '{method.Parameters[0].Type}'.");
    }

    public (ITypeSymbol Operand, ITypeSymbol Result) BuiltInCompoundTypes(ICompoundAssignmentOperation op)
    {
        // Roslyn synthesizes a signature for the operation between user conversions.
        // Only its types need specialization. The operator has no declaring member.
        if (compoundTypes.TryGetValue(op.Syntax, out var known)) return known;
        var signature = (IMethodSymbol)Model(op.Syntax).GetSymbolInfo(op.Syntax).Symbol!;
        return compoundTypes[op.Syntax] = (signature.Parameters[0].Type, signature.ReturnType);
    }

    public (ITypeSymbol Operand, CommonConversion Read, CommonConversion Write) IncrementConversions(IIncrementOrDecrementOperation op)
    {
        if (increments.TryGetValue(op.Syntax, out var known)) return known;
        var compilation = Model(op.Syntax).Compilation;
        var storage = op.Target.Type!;
        // An inherited operator can accept a base type and return a different
        // derived type. Roslyn exposes neither conversion as a child operation.
        if (op.OperatorMethod is { } method)
        {
            var operand = method.Parameters[0].Type;
            var read = compilation.ClassifyConversion(storage, operand);
            var write = compilation.ClassifyConversion(method.ReturnType, storage);
            return increments[op.Syntax] = (operand, read.ToCommonConversion(), write.ToCommonConversion());
        }

        // A built-in ++/-- reached via conversions exposes only the storage type.
        // Try supported numeric operand types in better-conversion order.
        ReadOnlySpan<SpecialType> kinds = [System_SByte, System_Byte, System_Int16, System_UInt16,
            System_Int32, System_UInt32, System_Int64, System_UInt64, System_Single, System_Double];
        foreach (var kind in kinds)
        {
            var number = compilation.GetSpecialType(kind);
            var read = compilation.ClassifyConversion(storage, number);
            if (!read.IsImplicit) continue;
            var write = compilation.ClassifyConversion(number, storage);
            return increments[op.Syntax] = (number, read.ToCommonConversion(), write.ToCommonConversion());
        }
        throw Error(op.Syntax, "Unsupported increment or decrement conversion.");
    }
}
