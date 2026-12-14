using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// CFG-based double-consumption checker for <see cref="ValueTaskSafetyAnalyzer"/> (<c>FE0507</c>),
/// flagging repeated <c>await</c> or <c>.AsTask()</c> consumption of the same <c>ValueTask</c>.
/// </summary>
internal static class ValueTaskDoubleConsumeAnalyzer
{
    public static void AnalyzeDoubleConsume(
        OperationBlockAnalysisContext context,
        DiagnosticDescriptor rule,
        INamedTypeSymbol? vt,
        INamedTypeSymbol? vtT)
    {
        foreach (IOperation root in context.OperationBlocks)
        {
            if (!ContainsValueTaskAwaitOrAsTask(root, vt, vtT))
            {
                continue;
            }

            IOperation top = root;
            while (top.Parent is not null)
            {
                top = top.Parent;
            }

            ControlFlowGraph? cfg = top switch
            {
                IMethodBodyOperation methodBody => ControlFlowGraph.Create(methodBody, context.CancellationToken),
                IBlockOperation blockOp => ControlFlowGraph.Create(blockOp, context.CancellationToken),
                _ => null,
            };

            if (cfg is not null)
            {
                AnalyzeCfg(cfg, rule, vt, vtT, context);
            }
        }
    }

    private static bool ContainsValueTaskAwaitOrAsTask(IOperation root, INamedTypeSymbol? vt, INamedTypeSymbol? vtT)
    {
        foreach (IOperation op in root.DescendantsAndSelf())
        {
            if (op is IAwaitOperation awaitOp && ValueTaskSafetyAnalyzer.IsValueTask(awaitOp.Operation.Type, vt, vtT))
            {
                return true;
            }

            if (op is IInvocationOperation { TargetMethod.Name: "AsTask", Instance: not null } inv
                && ValueTaskSafetyAnalyzer.IsValueTask(inv.Instance.Type, vt, vtT))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeCfg(
        ControlFlowGraph cfg,
        DiagnosticDescriptor rule,
        INamedTypeSymbol? vt,
        INamedTypeSymbol? vtT,
        OperationBlockAnalysisContext context)
    {
        int n = cfg.Blocks.Length;
        var inStates = new Dictionary<ISymbol, Location>[n];
        var outStates = new Dictionary<ISymbol, Location>[n];
        var preds = new List<int>[n];

        for (int i = 0; i < n; i++)
        {
            inStates[i] = new Dictionary<ISymbol, Location>(SymbolEqualityComparer.Default);
            outStates[i] = new Dictionary<ISymbol, Location>(SymbolEqualityComparer.Default);
            preds[i] = [];
        }

        for (int i = 0; i < n; i++)
        {
            BasicBlock b = cfg.Blocks[i];
            if (b.FallThroughSuccessor?.Destination is { } f)
            {
                preds[f.Ordinal].Add(i);
            }

            if (b.ConditionalSuccessor?.Destination is { } c)
            {
                preds[c.Ordinal].Add(i);
            }
        }

        bool changed = true;
        int iter = 0;
        while (changed && iter < 64)
        {
            changed = false;
            iter++;
            for (int i = 0; i < n; i++)
            {
                if (!cfg.Blocks[i].IsReachable)
                {
                    continue;
                }

                var state = new Dictionary<ISymbol, Location>(SymbolEqualityComparer.Default);
                foreach (int p in preds[i])
                {
                    foreach (KeyValuePair<ISymbol, Location> kv in outStates[p])
                    {
                        if (!state.ContainsKey(kv.Key))
                        {
                            state[kv.Key] = kv.Value;
                        }
                    }
                }

                inStates[i] = new Dictionary<ISymbol, Location>(state, SymbolEqualityComparer.Default);
                SimulateBlock(cfg.Blocks[i], state, rule, vt, vtT, report: false, context, null);

                if (!KeysEqual(outStates[i], state))
                {
                    outStates[i] = state;
                    changed = true;
                }
            }
        }

        var reported = new HashSet<Location>();
        for (int i = 0; i < n; i++)
        {
            if (!cfg.Blocks[i].IsReachable)
            {
                continue;
            }

            var state = new Dictionary<ISymbol, Location>(inStates[i], SymbolEqualityComparer.Default);
            SimulateBlock(cfg.Blocks[i], state, rule, vt, vtT, report: true, context, reported);
        }
    }

    private static bool KeysEqual(Dictionary<ISymbol, Location> a, Dictionary<ISymbol, Location> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (ISymbol key in a.Keys)
        {
            if (!b.ContainsKey(key))
            {
                return false;
            }
        }

        return true;
    }

    private static void SimulateBlock(
        BasicBlock block,
        Dictionary<ISymbol, Location> consumed,
        DiagnosticDescriptor rule,
        INamedTypeSymbol? vt,
        INamedTypeSymbol? vtT,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        foreach (IOperation op in block.Operations)
        {
            SimulateOperation(op, consumed, rule, vt, vtT, report, context, reported);
        }

        if (block.BranchValue is not null)
        {
            SimulateOperation(block.BranchValue, consumed, rule, vt, vtT, report, context, reported);
        }
    }

    private static void SimulateOperation(
        IOperation op,
        Dictionary<ISymbol, Location> consumed,
        DiagnosticDescriptor rule,
        INamedTypeSymbol? vt,
        INamedTypeSymbol? vtT,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        if (op is ISimpleAssignmentOperation assign)
        {
            SimulateOperation(assign.Value, consumed, rule, vt, vtT, report, context, reported);
            if (ExtractValueTaskSymbol(assign.Target, vt, vtT) is { } assigned)
            {
                consumed.Remove(assigned);
            }

            return;
        }

        if (op is IDeconstructionAssignmentOperation deconstruct)
        {
            SimulateOperation(deconstruct.Value, consumed, rule, vt, vtT, report, context, reported);
            ClearDeconstructedTargets(deconstruct.Target, consumed, vt, vtT);
            return;
        }

        if (op is IArgumentOperation { Parameter.RefKind: RefKind.Out } outArg
            && ExtractValueTaskSymbol(outArg.Value, vt, vtT) is { } outSym)
        {
            consumed.Remove(outSym);
            return;
        }

        if (op is IAwaitOperation awaitOp)
        {
            SimulateOperation(awaitOp.Operation, consumed, rule, vt, vtT, report, context, reported);
            if (ExtractAwaitedValueTaskSymbol(awaitOp.Operation, vt, vtT) is { } sym)
            {
                ConsumeOrReport(sym, awaitOp.Syntax.GetLocation(), "await", consumed, rule, report, context, reported);
            }

            return;
        }

        if (op is IInvocationOperation { TargetMethod.Name: "AsTask", Instance: not null } asTaskInv
            && ExtractValueTaskSymbol(asTaskInv.Instance, vt, vtT) is { } asTaskSym)
        {
            ConsumeOrReport(asTaskSym, asTaskInv.Syntax.GetLocation(), "AsTask()", consumed, rule, report, context, reported);
            return;
        }

        foreach (IOperation child in op.ChildOperations)
        {
            SimulateOperation(child, consumed, rule, vt, vtT, report, context, reported);
        }
    }

    private static void ClearDeconstructedTargets(
        IOperation target,
        Dictionary<ISymbol, Location> consumed,
        INamedTypeSymbol? vt,
        INamedTypeSymbol? vtT)
    {
        if (ExtractValueTaskSymbol(target, vt, vtT) is { } sym)
        {
            consumed.Remove(sym);
            return;
        }

        foreach (IOperation child in target.ChildOperations)
        {
            ClearDeconstructedTargets(child, consumed, vt, vtT);
        }
    }

    private static void ConsumeOrReport(
        ISymbol sym,
        Location loc,
        string actionName,
        Dictionary<ISymbol, Location> consumed,
        DiagnosticDescriptor rule,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        if (consumed.TryGetValue(sym, out Location? firstLoc))
        {
            if (report && reported is not null && reported.Add(loc))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    rule,
                    loc,
                    additionalLocations: [firstLoc],
                    $"cannot {actionName} ValueTask '{sym.Name}' more than once (already consumed)"));
            }
        }
        else
        {
            consumed[sym] = loc;
        }
    }

    private static ISymbol? ExtractAwaitedValueTaskSymbol(IOperation op, INamedTypeSymbol? vt, INamedTypeSymbol? vtT)
    {
        IOperation cur = op;
        while (cur is IConversionOperation or IDeclarationExpressionOperation)
        {
            cur = cur is IConversionOperation conv ? conv.Operand : ((IDeclarationExpressionOperation)cur).Expression;
        }

        if (cur is IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Instance: not null } cfg)
        {
            return ExtractValueTaskSymbol(cfg.Instance, vt, vtT);
        }

        return ExtractValueTaskSymbol(cur, vt, vtT);
    }

    private static ISymbol? ExtractValueTaskSymbol(IOperation op, INamedTypeSymbol? vt, INamedTypeSymbol? vtT)
    {
        IOperation cur = op;
        while (cur is IConversionOperation or IDeclarationExpressionOperation)
        {
            cur = cur is IConversionOperation conv ? conv.Operand : ((IDeclarationExpressionOperation)cur).Expression;
        }

        return cur switch
        {
            ILocalReferenceOperation local when ValueTaskSafetyAnalyzer.IsValueTask(local.Local.Type, vt, vtT) => local.Local,
            IParameterReferenceOperation param when ValueTaskSafetyAnalyzer.IsValueTask(param.Parameter.Type, vt, vtT) => param.Parameter,
            _ => null,
        };
    }
}
