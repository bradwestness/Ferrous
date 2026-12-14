using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// CFG-based borrow-invalidation analyzer tracking <c>CollectionsMarshal.AsSpan</c> and
/// <c>GetValueRefOrNullRef</c> / <c>GetValueRefOrAddDefault</c> borrows across collection mutations
/// for <see cref="CollectionMutationAnalyzer"/> (<c>FE0204</c>).
/// </summary>
internal static class CollectionsMarshalBorrowAnalyzer
{
    public static void AnalyzeOperationBlock(
        OperationBlockAnalysisContext context,
        DiagnosticDescriptor rule)
    {
        foreach (IOperation root in context.OperationBlocks)
        {
            if (!ContainsCollectionsMarshalBorrow(root))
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
                IConstructorBodyOperation ctorBody => ControlFlowGraph.Create(ctorBody, context.CancellationToken),
                IBlockOperation blockOp => ControlFlowGraph.Create(blockOp, context.CancellationToken),
                _ => null,
            };

            if (cfg is not null)
            {
                AnalyzeCollectionsMarshalCfg(cfg, context, rule);
            }
        }
    }

    private static bool ContainsCollectionsMarshalBorrow(IOperation root)
    {
        foreach (IOperation op in root.DescendantsAndSelf())
        {
            if (op is IInvocationOperation inv && CollectionMutationHelpers.TryGetMarshalBorrowKind(inv.TargetMethod, out _))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeCollectionsMarshalCfg(
        ControlFlowGraph cfg,
        OperationBlockAnalysisContext context,
        DiagnosticDescriptor rule)
    {
        int blockCount = cfg.Blocks.Length;
        var inStates = new Dictionary<ILocalSymbol, BorrowState>[blockCount];
        var outStates = new Dictionary<ILocalSymbol, BorrowState>[blockCount];
        var predecessors = new List<int>[blockCount];

        for (int i = 0; i < blockCount; i++)
        {
            inStates[i] = new Dictionary<ILocalSymbol, BorrowState>(SymbolEqualityComparer.Default);
            outStates[i] = new Dictionary<ILocalSymbol, BorrowState>(SymbolEqualityComparer.Default);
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
        int iterations = 0;
        while (changed && iterations < 64)
        {
            changed = false;
            iterations++;

            for (int i = 0; i < blockCount; i++)
            {
                BasicBlock block = cfg.Blocks[i];
                if (!block.IsReachable)
                {
                    continue;
                }

                Dictionary<ILocalSymbol, BorrowState> merged = MergePredecessors(predecessors[i], outStates);
                inStates[i] = merged;

                var state = new Dictionary<ILocalSymbol, BorrowState>(merged, SymbolEqualityComparer.Default);
                SimulateBlock(block, state, report: false, context, rule, null);

                if (!StatesEqual(outStates[i], state))
                {
                    outStates[i] = state;
                    changed = true;
                }
            }
        }

        var reported = new HashSet<Location>();
        for (int i = 0; i < blockCount; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            if (!block.IsReachable)
            {
                continue;
            }

            var state = new Dictionary<ILocalSymbol, BorrowState>(inStates[i], SymbolEqualityComparer.Default);
            SimulateBlock(block, state, report: true, context, rule, reported);
        }
    }

    private static Dictionary<ILocalSymbol, BorrowState> MergePredecessors(
        List<int> preds,
        Dictionary<ILocalSymbol, BorrowState>[] outStates)
    {
        var result = new Dictionary<ILocalSymbol, BorrowState>(SymbolEqualityComparer.Default);
        foreach (int pred in preds)
        {
            foreach (KeyValuePair<ILocalSymbol, BorrowState> kv in outStates[pred])
            {
                if (!result.TryGetValue(kv.Key, out BorrowState existing) || (!existing.IsInvalidated && kv.Value.IsInvalidated))
                {
                    result[kv.Key] = kv.Value;
                }
            }
        }

        return result;
    }

    private static bool StatesEqual(
        Dictionary<ILocalSymbol, BorrowState> a,
        Dictionary<ILocalSymbol, BorrowState> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<ILocalSymbol, BorrowState> kv in a)
        {
            if (!b.TryGetValue(kv.Key, out BorrowState other)
                || !SymbolEqualityComparer.Default.Equals(kv.Value.SourceCollection, other.SourceCollection)
                || kv.Value.IsInvalidated != other.IsInvalidated)
            {
                return false;
            }
        }

        return true;
    }

    private static void SimulateBlock(
        BasicBlock block,
        Dictionary<ILocalSymbol, BorrowState> state,
        bool report,
        OperationBlockAnalysisContext context,
        DiagnosticDescriptor rule,
        HashSet<Location>? reported)
    {
        foreach (IOperation op in block.Operations)
        {
            SimulateOperation(op, state, report, context, rule, reported);
        }

        if (block.BranchValue is not null)
        {
            SimulateOperation(block.BranchValue, state, report, context, rule, reported);
        }
    }

    private static void SimulateOperation(
        IOperation operation,
        Dictionary<ILocalSymbol, BorrowState> state,
        bool report,
        OperationBlockAnalysisContext context,
        DiagnosticDescriptor rule,
        HashSet<Location>? reported)
    {
        if (operation is ISimpleAssignmentOperation assign)
        {
            // Check right-hand side before updating target borrow
            SimulateOperation(assign.Value, state, report, context, rule, reported);

            if (assign.Target is ILocalReferenceOperation targetLocal)
            {
                if (targetLocal.Local.RefKind != RefKind.None && !assign.IsRef)
                {
                    // Writing through an existing ref local (e.g., r = 42) uses the borrowed reference.
                    CheckInvalidatedBorrowUse(targetLocal, state, report, context, rule, reported);
                    return;
                }

                if (CollectionMutationHelpers.Unwrap(assign.Value) is IInvocationOperation inv
                    && CollectionMutationHelpers.TryGetMarshalBorrowKind(inv.TargetMethod, out string? borrowKind)
                    && inv.Arguments.Length > 0
                    && CollectionMutationHelpers.ExtractCollectionSymbol(inv.Arguments[0].Value) is { } source)
                {
                    state[targetLocal.Local] = new BorrowState(source, borrowKind!, null, null);
                }
                else
                {
                    state.Remove(targetLocal.Local);
                }

                return;
            }

            // Writing through an invalidated borrow (e.g. span[0] = 1) is a use of the borrow.
            CheckInvalidatedBorrowUse(assign.Target, state, report, context, rule, reported);

            if (CollectionMutationHelpers.TryGetCollectionMutation(assign, out ISymbol? mutatedCol, out string? mutName))
            {
                InvalidateBorrowsFor(mutatedCol!, assign.Syntax.GetLocation(), mutName!, state);
            }

            return;
        }

        if (CollectionMutationHelpers.TryGetCollectionMutation(operation, out ISymbol? mutated, out string? mutationName))
        {
            foreach (IOperation child in operation.ChildOperations)
            {
                SimulateOperation(child, state, report, context, rule, reported);
            }

            InvalidateBorrowsFor(mutated!, operation.Syntax.GetLocation(), mutationName!, state);
            return;
        }

        if (operation is ILocalReferenceOperation localRef)
        {
            CheckInvalidatedBorrowUse(localRef, state, report, context, rule, reported);
            return;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            SimulateOperation(child, state, report, context, rule, reported);
        }
    }

    private static void CheckInvalidatedBorrowUse(
        IOperation op,
        Dictionary<ILocalSymbol, BorrowState> state,
        bool report,
        OperationBlockAnalysisContext context,
        DiagnosticDescriptor rule,
        HashSet<Location>? reported)
    {
        if (!report || reported is null)
        {
            return;
        }

        foreach (IOperation desc in op.DescendantsAndSelf())
        {
            if (desc is ILocalReferenceOperation localRef
                && state.TryGetValue(localRef.Local, out BorrowState borrow)
                && borrow.IsInvalidated
                && reported.Add(borrow.MutationLocation!))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    rule,
                    borrow.MutationLocation!,
                    additionalLocations: [localRef.Syntax.GetLocation()],
                    borrow.SourceCollection.Name,
                    borrow.MutationName!,
                    borrow.Kind,
                    localRef.Local.Name));
            }
        }
    }

    private static void InvalidateBorrowsFor(
        ISymbol collection,
        Location mutationLocation,
        string mutationName,
        Dictionary<ILocalSymbol, BorrowState> state)
    {
        var keysToUpdate = new List<ILocalSymbol>();
        foreach (KeyValuePair<ILocalSymbol, BorrowState> kv in state)
        {
            if (SymbolEqualityComparer.Default.Equals(kv.Value.SourceCollection, collection) && !kv.Value.IsInvalidated)
            {
                keysToUpdate.Add(kv.Key);
            }
        }

        foreach (ILocalSymbol key in keysToUpdate)
        {
            BorrowState existing = state[key];
            state[key] = new BorrowState(existing.SourceCollection, existing.Kind, mutationLocation, mutationName);
        }
    }

    private readonly struct BorrowState(
        ISymbol sourceCollection,
        string kind,
        Location? mutationLocation,
        string? mutationName)
    {
        public ISymbol SourceCollection { get; } = sourceCollection;

        public string Kind { get; } = kind;

        public Location? MutationLocation { get; } = mutationLocation;

        public string? MutationName { get; } = mutationName;

        public bool IsInvalidated => MutationLocation is not null;
    }
}
