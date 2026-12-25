using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace SynmerScript;

internal sealed partial class FunctionEmitter
{
    readonly Dictionary<ILabelSymbol, (IOperation Scope, string Label)> targets = new(SymbolEqualityComparer.Default);

    string Statements(IEnumerable<IOperation> operations) => string.Join('\n', operations.Select(Statement));

    string Statement(IOperation op)
    {
        switch (op)
        {
            case IBlockOperation block:
                var body = EnterLocals(block.Locals) + Statements(block.Operations);
                return block.Parent is IMethodBodyBaseOperation ? body : body + ClearLocals(block.Locals);
            case IVariableDeclarationGroupOperation group:
                return Statements(group.Declarations);
            case IVariableDeclarationOperation declaration:
                return Statements(declaration.Declarators);
            case IVariableDeclaratorOperation variable:
                if (variable.Symbol.IsConst)
                {
                    Constants.Check(compiler, variable.Initializer!.Value, binding);
                    compiler.RequireType(Closed(variable.Symbol.Type), variable.Syntax);
                    return "";
                }
                return variable.Initializer == null ? ""
                    : Finish(WriteLocal(variable.Symbol, variable.Initializer.Value, initializing: true));
            case IExpressionStatementOperation { Operation: ISimpleAssignmentOperation
                { IsRef: false, Target: ILocalReferenceOperation local } assign }:
                return Finish(WriteLocal(local.Local, assign.Value, initializing: false));
            case IExpressionStatementOperation expression:
                var value = Value(expression.Operation);
                return Finish(expression.Operation.Type?.SpecialType == SpecialType.System_Void
                    ? value : $"(drop {value})");
            case IConditionalOperation conditional:
                var test = Condition(Value(conditional.Condition));
                var yes = Statement(conditional.WhenTrue);
                var no = conditional.WhenFalse == null ? "" : $"(else {Statement(conditional.WhenFalse)})";
                return $"(if {test} (then {yes}) {no})";
            case IReturnOperation { Kind: OperationKind.Return } ret:
                return Return(ret.ReturnedValue);
            case IWhileLoopOperation loop:
                return Loop(loop, Condition(Value(loop.Condition!)), postTest: !loop.ConditionIsTop);
            case IForLoopOperation loop:
                var before = EnterLocals(loop.Locals) + Statements(loop.Before);
                var condition = loop.Condition == null ? null : Condition(Value(loop.Condition));
                return before + "\n" + Loop(loop, condition, step: Statements(loop.AtLoopBottom));
            case IForEachLoopOperation loop:
                return ForEach(loop);
            case ISwitchOperation selection:
                return Switch(selection);
            case IBranchOperation { BranchKind: BranchKind.Continue or BranchKind.Break } branch:
                return Branch(branch);
            case IEmptyOperation:
                return "";
            default:
                throw Error(op.Syntax, $"Unsupported statement '{op.Kind}'.");
        }
    }

    string ClearLocals(ImmutableArray<ILocalSymbol> locals)
    {
        if (locals.IsEmpty || roots.Count == 0) return "";
        var code = new StringBuilder();
        foreach (var local in locals)
        {
            if (local.IsConst) continue;
            var slot = cellRoots.TryGetValue(local, out var root) ? root : variables[local];
            if (slot.Local) continue;
            foreach (int offset in RootOffsets(slot.Type))
                code.Append($" (i32.store offset={offset} {slot.Place} (i32.const 0))");
        }
        return code.ToString();
    }

    string Branch(IBranchOperation branch)
    {
        var (target, label) = targets[branch.Target];
        if (roots.Count == 0) return $"(br {label})";
        var code = new StringBuilder();
        // A continue inside a switch also bypasses that switch's normal exit.
        for (var scope = branch.Parent; scope != target; scope = scope!.Parent)
        {
            if (scope is IBlockOperation block) code.Append(ClearLocals(block.Locals));
            if (scope is ISwitchCaseOperation section) code.Append(ClearLocals(section.Locals));
            if (scope is ISwitchOperation selection) code.Append(ClearLocals(selection.Locals));
        }
        return code.Append($" (br {label})").ToString();
    }

    string Loop(ILoopOperation loop, string? condition, bool postTest = false, string item = "", string step = "")
    {
        int id = targets.Count;
        string exit = $"$break{id}", next = $"$continue{id}", head = $"$loop{id}";
        targets.Add(loop.ExitLabel, (loop, exit));
        targets.Add(loop.ContinueLabel, (loop, next));

        // Continue exits the body so for increments and do/while tests still run.
        string check = condition == null ? "" : $"(br_if {exit} (i32.eqz {condition}))";
        string body = Statement(loop.Body);
        var locals = loop is IForLoopOperation f ? f.ConditionLocals : loop.Locals;
        // Condition variables need storage during the test. A foreach iteration
        // variable comes into scope only after the bounds check succeeds.
        string enter = EnterLocals(locals);
        string test = postTest ? "" : check;
        string iterationEnd = ClearLocals(locals);
        string loopEnd = loop is IForLoopOperation ? ClearLocals(loop.Locals) : "";
        return $"""
            (block {exit}
              (loop {head}
                {(loop is IForEachLoopOperation ? test + enter : enter + test)}
                {item}
                (block {next} {body})
                {step}
                {(postTest ? check : "")}
                {iterationEnd}
                (br {head})))
            {iterationEnd}{loopEnd}
            """;
    }

    string ForEach(IForEachLoopOperation loop)
    {
        if (loop.LoopControlVariable is not IVariableDeclaratorOperation variable)
            throw Error(loop.Syntax, "Foreach requires a by-value iteration variable.");

        var collection = Closed(loop.Collection.Type!);
        var source = Temp("i32");
        var (elementType, conversion) = compiler.Iteration(loop);
        var element = Closed(elementType);
        string capture, data, length;
        if (compiler.IsView(collection))
        {
            capture = Value(loop.Collection);
            data = $"(i32.load {Get(source)})";
            length = $"(i32.load offset=4 {Get(source)})";
        }
        else if (collection is INamedTypeSymbol array && compiler.Layouts.Types.TryGetValue(array, out var layout)
            && layout.Length > 0)
        {
            capture = StorageAddress(loop.Collection);
            data = Get(source);
            length = I32(layout.Length);
        }
        else throw Error(loop.Syntax, "Foreach requires an inline array, Span or ReadOnlySpan.");

        var index = Temp("i32");
        string snapshot = $"(local.set {source} {capture}) (local.set {index} (i32.const 0))";
        // Keep the owner of an interior address rooted until the loop exits.
        string release = DetachCleanup();
        string test = $"(i32.lt_u {Get(index)} {length})";
        string offset = $"(i32.mul {Get(index)} {I32(compiler.Layouts.SizeOf(element))})";
        string address = $"(i32.add {data} {offset})";
        var slot = variables[variable.Symbol];
        string value;
        if (conversion.IsIdentity)
            value = Aggregate(element) ? address : ReadAddress(element, address);
        else if (elementType is INamedTypeSymbol { IsTupleType: true } from &&
                 variable.Symbol.Type is INamedTypeSymbol { IsTupleType: true } to)
            // foreach casts each element to the iteration variable's declared type.
            value = ConvertTuple(from, to, ReadAddress(element, address), CheckedContext(loop.Syntax), variable.Syntax,
                explicitCast: true, destination: null);
        else
            value = Converted(conversion, new(element, address), slot.Type, CheckedContext(loop.Syntax), variable.Syntax);
        string item = Finish(Store(slot, value));
        string step = $"(local.set {index} {Add(Get(index), 1)})";
        return $"{snapshot}\n{Loop(loop, test, item: item, step: step)}{release}";
    }

    string Switch(ISwitchOperation selection)
    {
        var input = Closed(selection.Value.Type!);
        string key = Temp(Representation(input));
        string label = "$case" + targets.Count + "_";
        string exit = label + "end";
        int fallback = -1;
        targets.Add(selection.ExitLabel, (selection, exit));
        var code = new StringBuilder($"(block {exit}\n");
        code.Append(EnterLocals(selection.Locals));
        code.AppendLine($"(local.set {key} {Value(selection.Value)})");
        // A guard may allocate or replace the original reference before another case tests it.
        string release = DetachCleanup();

        // Each branch exits a block directly before the selected section's body.
        for (int i = selection.Cases.Length - 1; i >= 0; --i)
            code.AppendLine($"(block {label}{i}");
        for (int i = 0; i < selection.Cases.Length; ++i)
        {
            // A section owns its locals across all labels, including their guards.
            var section = selection.Cases[i];
            code.Append(EnterLocals(section.Locals));
            foreach (var clause in section.Clauses)
            {
                if (clause is IDefaultCaseClauseOperation)
                {
                    fallback = i;
                    continue;
                }
                var test = clause switch
                {
                    ISingleValueCaseClauseOperation single => MatchConstant(input, Get(key), single.Value),
                    IPatternCaseClauseOperation pattern => Match(input, Get(key), pattern.Pattern, pattern.Guard),
                    _ => throw Error(clause.Syntax, "Unsupported switch label.")
                };
                code.AppendLine($"(br_if {label}{i} {Condition(test)})");
            }
            // A default section can still win after all later guards fail.
            if (i != fallback) code.Append(ClearLocals(section.Locals));
        }
        if (fallback < 0) code.Append(release).AppendLine($"(br {exit})");
        else code.AppendLine($"(br {label}{fallback})");
        for (int i = 0; i < selection.Cases.Length; ++i)
        {
            var section = selection.Cases[i];
            code.AppendLine(")");
            code.Append(release);
            code.AppendLine(Statements(section.Body));
            // Only later sections bypass the pending default after entering it.
            if (i == fallback) release += ClearLocals(section.Locals);
        }
        return code.Append(')').Append(ClearLocals(selection.Locals)).ToString();
    }
}
