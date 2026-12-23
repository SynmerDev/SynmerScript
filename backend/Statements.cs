using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
                var body = Statements(block.Operations);
                return block.Parent is IMethodBodyBaseOperation ? body : body + ClearLocals(block.Locals);
            case IVariableDeclarationGroupOperation group:
                return Statements(group.Declarations);
            case IVariableDeclarationOperation declaration:
                return Statements(declaration.Declarators);
            case IVariableDeclaratorOperation variable:
                if (variable.Symbol.IsConst)
                    Constants.Check(compiler, variable.Initializer!.Value, binding);
                var initial = variable.Symbol.IsConst || variable.Initializer == null
                    ? null : Value(variable.Initializer.Value);
                return Finish(Declare(variable.Symbol, variable.Syntax, initial));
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
                var before = Statements(loop.Before);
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
            // A branch can precede a declaration in the same lexical scope.
            if (!variables.TryGetValue(local, out var slot) || slot.Local) continue;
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
        string iterationEnd = ClearLocals(loop is IForLoopOperation f ? f.ConditionLocals : loop.Locals);
        string loopEnd = loop is IForLoopOperation ? ClearLocals(loop.Locals) : "";
        return $"""
            (block {exit}
              (loop {head}
                {(postTest ? "" : check)}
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
        if (!compiler.IsView(loop.Collection.Type) || loop.LoopControlVariable is not IVariableDeclaratorOperation variable)
            throw Error(loop.Syntax, "Foreach requires a by-value iteration variable and a Span or ReadOnlySpan.");

        var element = ((INamedTypeSymbol)Closed(loop.Collection.Type!)).TypeArguments[0];
        var view = Temp("i32");
        var index = Temp("i32");
        string snapshot = $"(local.set {view} {Value(loop.Collection)}) (local.set {index} (i32.const 0))";
        // Keep the owner of a view into a heap object rooted until the loop exits.
        string release = DetachCleanup();
        string test = $"(i32.lt_u {Get(index)} (i32.load offset=4 {Get(view)}))";
        string offset = $"(i32.mul {Get(index)} {I32(compiler.Layouts.SizeOf(element))})";
        string address = $"(i32.add (i32.load {Get(view)}) {offset})";
        // Declare copies a struct directly from the source element into its iteration slot.
        string value = Aggregate(element) ? address : ReadAddress(element, address);
        if (!SymbolEqualityComparer.Default.Equals(Closed(variable.Symbol.Type), element))
        {
            var context = loop.Syntax.Ancestors().OfType<CheckedStatementSyntax>().FirstOrDefault();
            value = ConvertValue(Scalar(element), Scalar(Closed(variable.Symbol.Type)), value,
                context?.IsKind(SyntaxKind.CheckedStatement) == true, variable.Syntax);
        }
        string item = Finish(Declare(variable.Symbol, variable.Syntax, value));
        string step = $"(local.set {index} {Add(Get(index), 1)})";
        return $"{snapshot}\n{Loop(loop, test, item: item, step: step)}{release}";
    }

    string Switch(ISwitchOperation selection)
    {
        var type = Scalar(Closed(selection.Value.Type!));
        if (type is SpecialType.None or SpecialType.System_Boolean or SpecialType.System_Single or SpecialType.System_Double)
            throw Error(selection.Value.Syntax, "Switch requires an integer or enum value.");
        string wasm = Wasm(type);
        string key = Temp(wasm);
        string label = "$case" + targets.Count + "_";
        string exit = label + "end", fallback = exit;
        targets.Add(selection.ExitLabel, (selection, exit));
        var code = new StringBuilder($"(block {exit}\n");
        code.AppendLine(Finish($"(local.set {key} {Value(selection.Value)})"));

        // Each branch exits a block directly before the selected section's body.
        for (int i = selection.Cases.Length - 1; i >= 0; --i)
            code.AppendLine($"(block {label}{i}");
        for (int i = 0; i < selection.Cases.Length; ++i)
        {
            foreach (var clause in selection.Cases[i].Clauses)
            {
                if (clause is IDefaultCaseClauseOperation)
                    fallback = label + i;
                else if (clause is ISingleValueCaseClauseOperation single)
                {
                    Constants.Check(compiler, single.Value, binding);
                    string literal = Constant(type, single.Value.ConstantValue.Value);
                    code.AppendLine($"(br_if {label}{i} ({wasm}.eq {Get(key)} {literal}))");
                }
                else throw Error(clause.Syntax, "Switch labels must be constants or default.");
            }
        }
        code.AppendLine($"(br {fallback})");
        foreach (var section in selection.Cases)
        {
            code.AppendLine(")");
            code.AppendLine(Statements(section.Body));
        }
        return code.Append(')').Append(ClearLocals(selection.Locals)).ToString();
    }
}
