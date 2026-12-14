using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.States;

/// <summary>
/// CFG-based leak checker (<c>FE0303</c>) verifying that non-terminal <c>[Typestate]</c> locals
/// are transitioned, consumed, stored, or returned before leaving scope.
/// </summary>
internal static class TypestateLeakAnalyzer
{
    public static void AnalyzeOperationBlock(
        OperationBlockAnalysisContext context,
        DiagnosticDescriptor leakedTypestateRule,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol consumesSelfAttr,
        INamedTypeSymbol? consumingAttr)
    {
        foreach (IOperation root in context.OperationBlocks)
        {
            IOperation top = root;
            while (top.Parent is not null)
            {
                top = top.Parent;
            }

            ControlFlowGraph? cfg = top switch
            {
                IMethodBodyOperation methodBody => ControlFlowGraph.Create(methodBody, context.CancellationToken),
                IConstructorBodyOperation ctorBody => ControlFlowGraph.Create(ctorBody, context.CancellationToken),
                IBlockOperation blockOp => ControlFlowGraph.Create(blockOp, context.CancellationToken),
                _ => null,
            };

            if (cfg is null)
            {
                continue;
            }

            AnalyzeLeakCfg(cfg, context, leakedTypestateRule, typestateAttr, consumesSelfAttr, consumingAttr);
        }
    }

    private static void AnalyzeLeakCfg(
        ControlFlowGraph cfg,
        OperationBlockAnalysisContext context,
        DiagnosticDescriptor leakedTypestateRule,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol consumesSelfAttr,
        INamedTypeSymbol? consumingAttr)
    {
        int blockCount = cfg.Blocks.Length;
        var inStates = new HashSet<ILocalSymbol>[blockCount];
        var outStates = new HashSet<ILocalSymbol>[blockCount];
        var predecessors = new List<int>[blockCount];
        var declLocations = new Dictionary<ILocalSymbol, Location>(SymbolEqualityComparer.Default);

        for (int i = 0; i < blockCount; i++)
        {
            inStates[i] = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            outStates[i] = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            predecessors[i] = [];
        }

        for (int i = 0; i < blockCount; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            if (block.FallThroughSuccessor?.Destination is { } fall)
            {
                predecessors[fall.Ordinal].Add(i);
            }

            if (block.ConditionalSuccessor?.Destination is { } cond)
            {
                predecessors[cond.Ordinal].Add(i);
            }
        }

        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 0; i < blockCount; i++)
            {
                BasicBlock block = cfg.Blocks[i];
                var state = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
                foreach (int pred in predecessors[i])
                {
                    state.UnionWith(outStates[pred]);
                }

                inStates[i] = new HashSet<ILocalSymbol>(state, SymbolEqualityComparer.Default);

                foreach (IOperation op in block.Operations)
                {
                    ProcessLeakOperation(op, state, declLocations, typestateAttr, consumesSelfAttr, consumingAttr);
                }

                if (block.BranchValue is not null)
                {
                    ProcessLeakOperation(block.BranchValue, state, declLocations, typestateAttr, consumesSelfAttr, consumingAttr);
                    if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return
                        && ExtractLocal(block.BranchValue) is { } retLocal)
                    {
                        state.Remove(retLocal);
                    }
                }

                if (!state.SetEquals(outStates[i]))
                {
                    outStates[i] = state;
                    changed = true;
                }
            }
        }

        var reported = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        for (int i = 0; i < blockCount; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            bool isExit = block.Kind == BasicBlockKind.Exit
                || block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return;
            if (!isExit)
            {
                continue;
            }

            HashSet<ILocalSymbol> liveAtExit = block.Kind == BasicBlockKind.Exit ? inStates[i] : outStates[i];
            foreach (ILocalSymbol leaked in liveAtExit)
            {
                if (!reported.Add(leaked))
                {
                    continue;
                }

                Location loc = declLocations.TryGetValue(leaked, out Location? l)
                    ? l
                    : (leaked.Locations.Length > 0 ? leaked.Locations[0] : Location.None);

                context.ReportDiagnostic(Diagnostic.Create(
                    leakedTypestateRule,
                    loc,
                    leaked.Name,
                    leaked.Type.Name));
            }
        }
    }

    private static void ProcessLeakOperation(
        IOperation operation,
        HashSet<ILocalSymbol> live,
        Dictionary<ILocalSymbol, Location> declLocations,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol consumesSelfAttr,
        INamedTypeSymbol? consumingAttr)
    {
        switch (operation)
        {
            case ISimpleAssignmentOperation assign:
                ProcessLeakOperation(assign.Value, live, declLocations, typestateAttr, consumesSelfAttr, consumingAttr);

                // Storing a tracked local into a field/property/other variable transfers ownership.
                if (ExtractLocal(assign.Value) is { } movedLocal)
                {
                    live.Remove(movedLocal);
                }

                if (assign.Target is ILocalReferenceOperation targetLocal
                    && IsNonTerminalTypestate(targetLocal.Local.Type, typestateAttr, consumesSelfAttr))
                {
                    live.Add(targetLocal.Local);
                    declLocations[targetLocal.Local] = targetLocal.Syntax.GetLocation();
                }

                return;

            case IInvocationOperation invocation:
                if (invocation.Instance is not null)
                {
                    ProcessLeakOperation(invocation.Instance, live, declLocations, typestateAttr, consumesSelfAttr, consumingAttr);
                    if (TypestateAnalyzer.HasAttribute(invocation.TargetMethod, consumesSelfAttr)
                        && ExtractLocal(invocation.Instance) is { } receiverLocal)
                    {
                        live.Remove(receiverLocal);
                    }
                }

                foreach (IArgumentOperation arg in invocation.Arguments)
                {
                    ProcessLeakOperation(arg.Value, live, declLocations, typestateAttr, consumesSelfAttr, consumingAttr);
                    if (consumingAttr is not null
                        && arg.Parameter is not null
                        && TypestateAnalyzer.HasAttribute(arg.Parameter, consumingAttr)
                        && ExtractLocal(arg.Value) is { } consumedArg)
                    {
                        live.Remove(consumedArg);
                    }
                }

                return;

            case IReturnOperation ret when ret.ReturnedValue is not null:
                ProcessLeakOperation(ret.ReturnedValue, live, declLocations, typestateAttr, consumesSelfAttr, consumingAttr);
                if (ExtractLocal(ret.ReturnedValue) is { } retLocal)
                {
                    live.Remove(retLocal);
                }

                return;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            ProcessLeakOperation(child, live, declLocations, typestateAttr, consumesSelfAttr, consumingAttr);
        }
    }

    private static bool IsNonTerminalTypestate(
        ITypeSymbol type,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol consumesSelfAttr)
    {
        if (!TypestateAnalyzer.TryGetTypestateInfo(type, typestateAttr, out _, out bool isTerminal))
        {
            return false;
        }

        if (isTerminal)
        {
            return false;
        }

        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IMethodSymbol method && !method.IsStatic && TypestateAnalyzer.HasAttribute(method, consumesSelfAttr))
            {
                return true;
            }
        }

        return false;
    }

    private static ILocalSymbol? ExtractLocal(IOperation operation)
    {
        IOperation current = operation;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current is ILocalReferenceOperation localRef ? localRef.Local : null;
    }
}
