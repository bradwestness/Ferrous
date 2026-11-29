using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Flow-sensitive Roslyn diagnostic analyzer built on Roslyn's <see cref="ControlFlowGraph"/>
/// that enforces affine move semantics for <c>[Consuming]</c> parameters and <c>[ConsumesSelf]</c> methods.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class OwnershipAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// Diagnostic ID reported when a value is definitely used after being moved/consumed.
    /// </summary>
    public const string UseAfterMoveDiagnosticId = "FE0200";

    /// <summary>
    /// Diagnostic ID reported when a value may have been moved on a preceding branch or loop iteration.
    /// </summary>
    public const string UseAfterPossibleMoveDiagnosticId = "FE0201";

    private const string ConsumingAttributeName = "Ferrous.ConsumingAttribute";
    private const string ConsumesSelfAttributeName = "Ferrous.ConsumesSelfAttribute";

    private static readonly DiagnosticDescriptor UseAfterMoveRule = new(
        id: UseAfterMoveDiagnosticId,
        title: "Use of moved value",
        messageFormat: "Value '{0}' was already consumed and cannot be used again",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A variable passed to a [Consuming] parameter or used as the receiver of a [ConsumesSelf] method cannot be read, mutated, or consumed again unless reassigned.");

    private static readonly DiagnosticDescriptor UseAfterPossibleMoveRule = new(
        id: UseAfterPossibleMoveDiagnosticId,
        title: "Use of possibly moved value",
        messageFormat: "Value '{0}' may have been consumed on another branch or loop iteration",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A variable that may have been consumed on a conditional branch or prior loop iteration cannot be used unless definitely reassigned.");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [UseAfterMoveRule, UseAfterPossibleMoveRule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            INamedTypeSymbol? consumingAttr = compilationContext.Compilation.GetTypeByMetadataName(ConsumingAttributeName);
            INamedTypeSymbol? consumesSelfAttr = compilationContext.Compilation.GetTypeByMetadataName(ConsumesSelfAttributeName);

            if (consumingAttr is null && consumesSelfAttr is null)
            {
                return;
            }

            compilationContext.RegisterOperationBlockAction(
                blockContext => AnalyzeOperationBlock(blockContext, consumingAttr, consumesSelfAttr));
        });
    }

    private static void AnalyzeOperationBlock(
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr)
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

            AnalyzeCfg(cfg, context, consumingAttr, consumesSelfAttr);
        }
    }

    private static void AnalyzeCfg(
        ControlFlowGraph cfg,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr)
    {
        int blockCount = cfg.Blocks.Length;
        var inStates = new Dictionary<ISymbol, MoveState>[blockCount];
        var outStates = new Dictionary<ISymbol, MoveState>[blockCount];
        var predecessors = new List<int>[blockCount];

        for (int i = 0; i < blockCount; i++)
        {
            inStates[i] = new Dictionary<ISymbol, MoveState>(SymbolEqualityComparer.Default);
            outStates[i] = new Dictionary<ISymbol, MoveState>(SymbolEqualityComparer.Default);
            predecessors[i] = [];
        }

        for (int i = 0; i < blockCount; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            if (block.FallThroughSuccessor?.Destination is BasicBlock fall)
            {
                predecessors[fall.Ordinal].Add(i);
            }

            if (block.ConditionalSuccessor?.Destination is BasicBlock cond)
            {
                predecessors[cond.Ordinal].Add(i);
            }
        }

        // Fixed-point forward data-flow iteration
        bool changed = true;
        int iterations = 0;
        const int maxIterations = 64;

        while (changed && iterations < maxIterations)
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

                Dictionary<ISymbol, MoveState> merged = MergePredecessors(predecessors[i], outStates, cfg);
                inStates[i] = merged;

                var state = new Dictionary<ISymbol, MoveState>(merged, SymbolEqualityComparer.Default);
                SimulateBlock(cfg, block, state, report: false, context, consumingAttr, consumesSelfAttr, null);

                if (!StatesEqual(outStates[i], state))
                {
                    outStates[i] = state;
                    changed = true;
                }
            }
        }

        // Final diagnostic-reporting pass using converged inStates
        var reportedLocations = new HashSet<Location>();
        for (int i = 0; i < blockCount; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            if (!block.IsReachable)
            {
                continue;
            }

            var state = new Dictionary<ISymbol, MoveState>(inStates[i], SymbolEqualityComparer.Default);
            SimulateBlock(cfg, block, state, report: true, context, consumingAttr, consumesSelfAttr, reportedLocations);
        }
    }

    private static Dictionary<ISymbol, MoveState> MergePredecessors(
        List<int> predOrdinals,
        Dictionary<ISymbol, MoveState>[] outStates,
        ControlFlowGraph cfg)
    {
        var result = new Dictionary<ISymbol, MoveState>(SymbolEqualityComparer.Default);
        var reachablePreds = new List<int>(predOrdinals.Count);
        foreach (int p in predOrdinals)
        {
            if (cfg.Blocks[p].IsReachable)
            {
                reachablePreds.Add(p);
            }
        }

        if (reachablePreds.Count == 0)
        {
            return result;
        }

        var allSymbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (int p in reachablePreds)
        {
            foreach (ISymbol sym in outStates[p].Keys)
            {
                allSymbols.Add(sym);
            }
        }

        foreach (ISymbol sym in allSymbols)
        {
            MoveState? combined = null;
            foreach (int p in reachablePreds)
            {
                MoveState predState = outStates[p].TryGetValue(sym, out MoveState s) ? s : MoveState.Live;
                combined = combined is null ? predState : Join(combined.Value, predState);
            }

            if (combined is not null && combined.Value != MoveState.Live)
            {
                result[sym] = combined.Value;
            }
        }

        return result;
    }

    private static MoveState Join(MoveState a, MoveState b)
        => a == b ? a : MoveState.MaybeMoved;

    private static bool StatesEqual(Dictionary<ISymbol, MoveState> a, Dictionary<ISymbol, MoveState> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<ISymbol, MoveState> kvp in a)
        {
            if (!b.TryGetValue(kvp.Key, out MoveState other) || other != kvp.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static void SimulateBlock(
        ControlFlowGraph cfg,
        BasicBlock block,
        Dictionary<ISymbol, MoveState> state,
        bool report,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        HashSet<Location>? reportedLocations)
    {
        foreach (IOperation op in block.Operations)
        {
            VisitOperation(cfg, op, state, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
        }

        if (block.BranchValue is not null)
        {
            VisitOperation(cfg, block.BranchValue, state, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
        }
    }

    private static void VisitOperation(
        ControlFlowGraph cfg,
        IOperation operation,
        Dictionary<ISymbol, MoveState> state,
        bool report,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        HashSet<Location>? reportedLocations)
    {
        switch (operation)
        {
            case ISimpleAssignmentOperation assignment:
                // Evaluate RHS first so `x = ConsumeAndReturn(x)` checks `x` before reviving it
                VisitOperation(cfg, assignment.Value, state, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                ISymbol? assignedSymbol = TryGetTrackedSymbol(assignment.Target);
                if (assignedSymbol is not null)
                {
                    state.Remove(assignedSymbol);
                }
                else
                {
                    // Member or indexer assignment (e.g. `x.Prop = 1`) reads `x`
                    VisitOperation(cfg, assignment.Target, state, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                }

                return;

            case IVariableDeclaratorOperation declarator:
                if (declarator.Initializer is not null)
                {
                    VisitOperation(cfg, declarator.Initializer.Value, state, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                }

                state.Remove(declarator.Symbol);
                return;

            case IInvocationOperation invocation:
                if (invocation.Instance is not null)
                {
                    VisitOperation(cfg, invocation.Instance, state, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                }

                foreach (IArgumentOperation arg in invocation.Arguments)
                {
                    VisitOperation(cfg, arg.Value, state, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                }

                // Apply consumption AFTER checking all operands for prior moves
                if (consumesSelfAttr is not null &&
                    invocation.Instance is not null &&
                    HasAttribute(invocation.TargetMethod, consumesSelfAttr))
                {
                    ISymbol? receiver = TryGetTrackedSymbol(UnwrapConversions(invocation.Instance));
                    if (receiver is not null)
                    {
                        state[receiver] = MoveState.Moved;
                    }
                }

                if (consumingAttr is not null)
                {
                    foreach (IArgumentOperation arg in invocation.Arguments)
                    {
                        if (arg.Parameter is not null && HasAttribute(arg.Parameter, consumingAttr))
                        {
                            ISymbol? argSym = TryGetTrackedSymbol(UnwrapConversions(arg.Value));
                            if (argSym is not null)
                            {
                                state[argSym] = MoveState.Moved;
                            }
                        }
                    }
                }

                return;

            case IObjectCreationOperation creation:
                foreach (IArgumentOperation arg in creation.Arguments)
                {
                    VisitOperation(cfg, arg.Value, state, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                }

                if (creation.Initializer is not null)
                {
                    VisitOperation(cfg, creation.Initializer, state, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                }

                if (consumingAttr is not null)
                {
                    foreach (IArgumentOperation arg in creation.Arguments)
                    {
                        if (arg.Parameter is not null && HasAttribute(arg.Parameter, consumingAttr))
                        {
                            ISymbol? argSym = TryGetTrackedSymbol(UnwrapConversions(arg.Value));
                            if (argSym is not null)
                            {
                                state[argSym] = MoveState.Moved;
                            }
                        }
                    }
                }

                return;

            case ILocalReferenceOperation localRef:
                CheckUse(localRef.Local, localRef.Syntax.GetLocation(), state, report, context, reportedLocations);
                return;

            case IParameterReferenceOperation paramRef:
                CheckUse(paramRef.Parameter, paramRef.Syntax.GetLocation(), state, report, context, reportedLocations);
                return;

            case IFlowAnonymousFunctionOperation flowAnon:
                if (report)
                {
                    ControlFlowGraph anonCfg = cfg.GetAnonymousFunctionControlFlowGraph(flowAnon, context.CancellationToken);
                    foreach (BasicBlock anonBlock in anonCfg.Blocks)
                    {
                        foreach (IOperation anonOp in anonBlock.Operations)
                        {
                            VisitClosureReferences(anonOp, state, report, context, reportedLocations);
                        }

                        if (anonBlock.BranchValue is not null)
                        {
                            VisitClosureReferences(anonBlock.BranchValue, state, report, context, reportedLocations);
                        }
                    }
                }

                return;

            default:
                foreach (IOperation child in operation.ChildOperations)
                {
                    VisitOperation(cfg, child, state, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                }

                return;
        }
    }

    private static void VisitClosureReferences(
        IOperation operation,
        Dictionary<ISymbol, MoveState> outerState,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reportedLocations)
    {
        switch (operation)
        {
            case ILocalReferenceOperation localRef:
                CheckUse(localRef.Local, localRef.Syntax.GetLocation(), outerState, report, context, reportedLocations);
                return;
            case IParameterReferenceOperation paramRef:
                CheckUse(paramRef.Parameter, paramRef.Syntax.GetLocation(), outerState, report, context, reportedLocations);
                return;
            default:
                foreach (IOperation child in operation.ChildOperations)
                {
                    VisitClosureReferences(child, outerState, report, context, reportedLocations);
                }

                return;
        }
    }

    private static void CheckUse(
        ISymbol symbol,
        Location location,
        Dictionary<ISymbol, MoveState> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reportedLocations)
    {
        if (!report || reportedLocations is null)
        {
            return;
        }

        if (!state.TryGetValue(symbol, out MoveState moveState) || moveState == MoveState.Live)
        {
            return;
        }

        if (!reportedLocations.Add(location))
        {
            return;
        }

        DiagnosticDescriptor descriptor = moveState == MoveState.Moved
            ? UseAfterMoveRule
            : UseAfterPossibleMoveRule;

        context.ReportDiagnostic(Diagnostic.Create(descriptor, location, symbol.Name));
    }

    private static ISymbol? TryGetTrackedSymbol(IOperation operation) => operation switch
    {
        ILocalReferenceOperation localRef => localRef.Local,
        IParameterReferenceOperation paramRef => paramRef.Parameter,
        _ => null,
    };

    private static IOperation UnwrapConversions(IOperation operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol attributeSymbol)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, attributeSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private enum MoveState
    {
        Live = 0,
        MaybeMoved = 1,
        Moved = 2,
    }
}
