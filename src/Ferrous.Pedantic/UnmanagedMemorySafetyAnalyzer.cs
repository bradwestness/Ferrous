using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// CFG-based Roslyn diagnostic analyzer (<c>FE0442</c>) tracking unmanaged memory allocations
/// (<c>NativeMemory.Alloc*</c>, <c>Marshal.AllocHGlobal</c>/<c>AllocCoTaskMem</c>) and
/// <c>GCHandle.Alloc</c> handles for leaks, double-frees, and use-after-free.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UnmanagedMemorySafetyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for unmanaged memory or <c>GCHandle</c> leak, double-free, or use-after-free.</summary>
    public const string DiagnosticId = FerrousDiagnostics.UnmanagedMemorySafety;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor UnmanagedMemoryRule = new(
        id: DiagnosticId,
        title: "Unmanaged memory or GCHandle leak, double-free, or use-after-free",
        messageFormat: "unmanaged {0} '{1}' {2}; help: {3}",
        category: "Reliability",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UnmanagedMemoryRule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterOperationBlockAction(AnalyzeOperationBlock);
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context)
    {
        foreach (IOperation root in context.OperationBlocks)
        {
            if (!ContainsUnmanagedAlloc(root))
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
                AnalyzeCfg(cfg, context);
            }
        }
    }

    private static bool ContainsUnmanagedAlloc(IOperation root)
    {
        foreach (IOperation op in root.DescendantsAndSelf())
        {
            if (op is IInvocationOperation inv && TryGetAllocKind(inv.TargetMethod, out _))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeCfg(ControlFlowGraph cfg, OperationBlockAnalysisContext context)
    {
        int n = cfg.Blocks.Length;
        var inStates = new Dictionary<ILocalSymbol, AllocState>[n];
        var outStates = new Dictionary<ILocalSymbol, AllocState>[n];
        List<int>[] preds = BuildPredecessors(cfg);

        for (int i = 0; i < n; i++)
        {
            inStates[i] = new Dictionary<ILocalSymbol, AllocState>(SymbolEqualityComparer.Default);
            outStates[i] = new Dictionary<ILocalSymbol, AllocState>(SymbolEqualityComparer.Default);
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

                Dictionary<ILocalSymbol, AllocState> merged = MergePredecessors(preds[i], outStates);
                inStates[i] = merged;

                var state = new Dictionary<ILocalSymbol, AllocState>(merged, SymbolEqualityComparer.Default);
                SimulateBlock(cfg.Blocks[i], state, report: false, context, null);

                if (!StatesEqual(outStates[i], state))
                {
                    outStates[i] = state;
                    changed = true;
                }
            }
        }

        ReportDiagnostics(cfg, inStates, context);
    }

    private static List<int>[] BuildPredecessors(ControlFlowGraph cfg)
    {
        int n = cfg.Blocks.Length;
        var preds = new List<int>[n];
        for (int i = 0; i < n; i++)
        {
            preds[i] = [];
        }

        for (int i = 0; i < n; i++)
        {
            BasicBlock b = cfg.Blocks[i];
            AddBranchEdges(b.FallThroughSuccessor, i, preds, n);
            AddBranchEdges(b.ConditionalSuccessor, i, preds, n);
        }

        return preds;
    }

    private static void AddBranchEdges(ControlFlowBranch? branch, int sourceOrdinal, List<int>[] preds, int blockCount)
    {
        if (branch is null)
        {
            return;
        }

        if (branch.FinallyRegions.Length > 0)
        {
            int cur = sourceOrdinal;
            foreach (ControlFlowRegion fin in branch.FinallyRegions)
            {
                if (fin.FirstBlockOrdinal >= 0 && fin.FirstBlockOrdinal < blockCount)
                {
                    preds[fin.FirstBlockOrdinal].Add(cur);
                    cur = fin.LastBlockOrdinal >= 0 && fin.LastBlockOrdinal < blockCount
                        ? fin.LastBlockOrdinal
                        : fin.FirstBlockOrdinal;
                }
            }

            if (branch.Destination is { } destAfterFin)
            {
                preds[destAfterFin.Ordinal].Add(cur);
            }

            return;
        }

        if (branch.Destination is { } dest)
        {
            preds[dest.Ordinal].Add(sourceOrdinal);
        }
    }

    private static void ReportDiagnostics(
        ControlFlowGraph cfg,
        Dictionary<ILocalSymbol, AllocState>[] inStates,
        OperationBlockAnalysisContext context)
    {
        var reported = new HashSet<Location>();
        for (int i = 0; i < cfg.Blocks.Length; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            if (!block.IsReachable)
            {
                continue;
            }

            var state = new Dictionary<ILocalSymbol, AllocState>(inStates[i], SymbolEqualityComparer.Default);
            SimulateBlock(block, state, report: true, context, reported);

            bool isExit = block.Kind == BasicBlockKind.Exit
                || block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return;
            if (!isExit)
            {
                continue;
            }

            Dictionary<ILocalSymbol, AllocState> liveAtExit = block.Kind == BasicBlockKind.Exit ? inStates[i] : state;
            foreach (KeyValuePair<ILocalSymbol, AllocState> kv in liveAtExit)
            {
                if (kv.Value.Status == AllocStatus.Allocated && reported.Add(kv.Value.OriginLocation))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        UnmanagedMemoryRule,
                        kv.Value.OriginLocation,
                        kv.Value.Kind,
                        kv.Key.Name,
                        "may leak without being freed on all exit paths",
                        $"free '{kv.Key.Name}' in a 'finally' block or via 'ScopeGuard.Defer'"));
                }
            }
        }
    }

    private static Dictionary<ILocalSymbol, AllocState> MergePredecessors(
        List<int> preds,
        Dictionary<ILocalSymbol, AllocState>[] outStates)
    {
        var result = new Dictionary<ILocalSymbol, AllocState>(SymbolEqualityComparer.Default);
        foreach (int p in preds)
        {
            foreach (KeyValuePair<ILocalSymbol, AllocState> kv in outStates[p])
            {
                if (!result.TryGetValue(kv.Key, out AllocState existing)
                    || (existing.Status == AllocStatus.Freed && kv.Value.Status == AllocStatus.Allocated))
                {
                    result[kv.Key] = kv.Value;
                }
            }
        }

        return result;
    }

    private static bool StatesEqual(Dictionary<ILocalSymbol, AllocState> a, Dictionary<ILocalSymbol, AllocState> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<ILocalSymbol, AllocState> kv in a)
        {
            if (!b.TryGetValue(kv.Key, out AllocState other) || kv.Value.Status != other.Status)
            {
                return false;
            }
        }

        return true;
    }

    private static void SimulateBlock(
        BasicBlock block,
        Dictionary<ILocalSymbol, AllocState> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        foreach (IOperation op in block.Operations)
        {
            SimulateOperation(op, state, report, context, reported);
        }

        if (block.BranchValue is not null)
        {
            SimulateOperation(block.BranchValue, state, report, context, reported);
            if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return
                && Unwrap(block.BranchValue) is ILocalReferenceOperation retLocal)
            {
                state.Remove(retLocal.Local);
            }
        }
    }

    private static void SimulateOperation(
        IOperation op,
        Dictionary<ILocalSymbol, AllocState> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        switch (op)
        {
            case ISimpleAssignmentOperation assign:
                SimulateAssignment(assign, state, report, context, reported);
                return;

            case IInvocationOperation inv:
                SimulateInvocation(inv, state, report, context, reported);
                return;

            case ILocalReferenceOperation localRef:
                CheckUseAfterFree(localRef, state, report, context, reported);
                return;
        }

        foreach (IOperation child in op.ChildOperations)
        {
            SimulateOperation(child, state, report, context, reported);
        }
    }

    private static void SimulateAssignment(
        ISimpleAssignmentOperation assign,
        Dictionary<ILocalSymbol, AllocState> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        SimulateOperation(assign.Value, state, report, context, reported);
        if (Unwrap(assign.Value) is ILocalReferenceOperation transferred
            && assign.Target is IFieldReferenceOperation or IPropertyReferenceOperation or IParameterReferenceOperation { Parameter.RefKind: RefKind.Out or RefKind.Ref })
        {
            state.Remove(transferred.Local);
            return;
        }

        if (assign.Target is ILocalReferenceOperation targetLocal)
        {
            if (Unwrap(assign.Value) is IInvocationOperation allocInv
                && TryGetAllocKind(allocInv.TargetMethod, out string? allocKind))
            {
                state[targetLocal.Local] = new AllocState(AllocStatus.Allocated, allocKind!, targetLocal.Syntax.GetLocation(), null);
            }
            else
            {
                state.Remove(targetLocal.Local);
            }

            return;
        }

        SimulateOperation(assign.Target, state, report, context, reported);
    }

    private static void SimulateInvocation(
        IInvocationOperation inv,
        Dictionary<ILocalSymbol, AllocState> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        if (TryExtractFreedLocal(inv, out ILocalSymbol? freedLocal))
        {
            HandleFree(inv, freedLocal!, state, report, context, reported);
            return;
        }

        string? containingType = inv.TargetMethod.ContainingType?.ToDisplayString();
        if (((containingType == "Ferrous.Guard.ScopeGuard" && inv.TargetMethod.Name == "Defer")
                || (containingType == "System.Runtime.InteropServices.GCHandle" && inv.TargetMethod.Name == "ToIntPtr"))
            && inv.Arguments.Length > 0
            && Unwrap(inv.Arguments[0].Value) is ILocalReferenceOperation transferredLocal)
        {
            state.Remove(transferredLocal.Local);
            return;
        }
        foreach (IOperation child in inv.ChildOperations)
        {
            SimulateOperation(child, state, report, context, reported);
        }
    }

    private static void HandleFree(
        IInvocationOperation inv,
        ILocalSymbol freedLocal,
        Dictionary<ILocalSymbol, AllocState> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        if (!state.TryGetValue(freedLocal, out AllocState existing))
        {
            return;
        }

        if (existing.Status == AllocStatus.Freed && report && reported is not null && reported.Add(inv.Syntax.GetLocation()))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                UnmanagedMemoryRule,
                inv.Syntax.GetLocation(),
                additionalLocations: existing.FreeLocation is not null ? [existing.FreeLocation] : [],
                existing.Kind,
                freedLocal.Name,
                "is freed more than once (double-free)",
                $"ensure '{freedLocal.Name}' is freed at most once"));
        }
        else
        {
            state[freedLocal] = new AllocState(AllocStatus.Freed, existing.Kind, existing.OriginLocation, inv.Syntax.GetLocation());
        }
    }

    private static void CheckUseAfterFree(
        ILocalReferenceOperation localRef,
        Dictionary<ILocalSymbol, AllocState> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        if (report
            && reported is not null
            && state.TryGetValue(localRef.Local, out AllocState useState)
            && useState.Status == AllocStatus.Freed
            && reported.Add(localRef.Syntax.GetLocation()))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                UnmanagedMemoryRule,
                localRef.Syntax.GetLocation(),
                additionalLocations: useState.FreeLocation is not null ? [useState.FreeLocation] : [],
                useState.Kind,
                localRef.Local.Name,
                "is used after being freed (use-after-free)",
                $"finish all accesses to '{localRef.Local.Name}' before freeing it"));
        }
    }

    private static bool TryGetAllocKind(IMethodSymbol method, out string? kind)
    {
        string? type = method.ContainingType?.ToDisplayString();
        if (type == "System.Runtime.InteropServices.NativeMemory"
            && method.Name is "Alloc" or "AllocZeroed" or "AlignedAlloc")
        {
            kind = "pointer";
            return true;
        }

        if (type == "System.Runtime.InteropServices.Marshal"
            && method.Name is "AllocHGlobal" or "AllocCoTaskMem")
        {
            kind = "pointer";
            return true;
        }

        if (type == "System.Runtime.InteropServices.GCHandle" && method.Name == "Alloc")
        {
            kind = "GCHandle";
            return true;
        }

        kind = null;
        return false;
    }

    private static bool TryExtractFreedLocal(IInvocationOperation inv, out ILocalSymbol? local)
    {
        string? type = inv.TargetMethod.ContainingType?.ToDisplayString();
        if (type == "System.Runtime.InteropServices.NativeMemory"
            && inv.TargetMethod.Name is "Free" or "AlignedFree"
            && inv.Arguments.Length >= 1
            && Unwrap(inv.Arguments[0].Value) is ILocalReferenceOperation nativeLocal)
        {
            local = nativeLocal.Local;
            return true;
        }

        if (type == "System.Runtime.InteropServices.Marshal"
            && inv.TargetMethod.Name is "FreeHGlobal" or "FreeCoTaskMem"
            && inv.Arguments.Length >= 1
            && Unwrap(inv.Arguments[0].Value) is ILocalReferenceOperation marshalLocal)
        {
            local = marshalLocal.Local;
            return true;
        }

        if (type == "System.Runtime.InteropServices.GCHandle"
            && inv.TargetMethod.Name == "Free"
            && inv.Instance is not null
            && Unwrap(inv.Instance) is ILocalReferenceOperation gcLocal)
        {
            local = gcLocal.Local;
            return true;
        }

        local = null;
        return false;
    }

    private static IOperation Unwrap(IOperation op)
    {
        IOperation current = op;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current;
    }

    private enum AllocStatus
    {
        Allocated,
        Freed,
    }

    private readonly struct AllocState(AllocStatus status, string kind, Location originLocation, Location? freeLocation)
    {
        public AllocStatus Status { get; } = status;

        public string Kind { get; } = kind;

        public Location OriginLocation { get; } = originLocation;

        public Location? FreeLocation { get; } = freeLocation;
    }
}
