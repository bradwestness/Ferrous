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
    public const string UseAfterMoveDiagnosticId = FerrousDiagnostics.UseAfterMove;

    /// <summary>
    /// Diagnostic ID reported when a value may have been moved on a preceding branch or loop iteration.
    /// </summary>
    public const string UseAfterPossibleMoveDiagnosticId = FerrousDiagnostics.ConditionalUseAfterMove;

    private const string ConsumingAttributeName = "Ferrous.ConsumingAttribute";
    private const string ConsumesSelfAttributeName = "Ferrous.ConsumesSelfAttribute";
    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Ownership-Analyzer";

    private static readonly DiagnosticDescriptor UseAfterMoveRule = new(
        id: UseAfterMoveDiagnosticId,
        title: "Use of moved value",
        messageFormat: "use of moved value '{0}': {1}; help: reassign '{0}' before reusing it, or avoid consuming it",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A variable passed to a [Consuming] parameter or used as the receiver of a [ConsumesSelf] method cannot be read, mutated, or consumed again unless reassigned.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor UseAfterPossibleMoveRule = new(
        id: UseAfterPossibleMoveDiagnosticId,
        title: "Use of possibly moved value",
        messageFormat: "use of possibly moved value '{0}': {1}; help: ensure '{0}' is definitely reassigned before use",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A variable that may have been consumed on a conditional branch or prior loop iteration cannot be used unless definitely reassigned.",
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UseAfterMoveRule, UseAfterPossibleMoveRule];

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
        var inStates = new Dictionary<ISymbol, MoveInfo>[blockCount];
        var outStates = new Dictionary<ISymbol, MoveInfo>[blockCount];
        var predecessors = new List<int>[blockCount];

        for (int i = 0; i < blockCount; i++)
        {
            inStates[i] = new Dictionary<ISymbol, MoveInfo>(SymbolEqualityComparer.Default);
            outStates[i] = new Dictionary<ISymbol, MoveInfo>(SymbolEqualityComparer.Default);
            predecessors[i] = [];
        }

        for (int i = 0; i < blockCount; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            MoveDataflowState.AddBranchPredecessors(block.FallThroughSuccessor, i, predecessors);
            MoveDataflowState.AddBranchPredecessors(block.ConditionalSuccessor, i, predecessors);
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

                Dictionary<ISymbol, MoveInfo> merged = MoveDataflowState.MergePredecessors(predecessors[i], outStates, cfg);
                inStates[i] = merged;

                var state = new Dictionary<ISymbol, MoveInfo>(merged, SymbolEqualityComparer.Default);
                SimulateBlock(cfg, block, state, report: false, context, consumingAttr, consumesSelfAttr, null);

                if (!MoveDataflowState.StatesEqual(outStates[i], state))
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

            var state = new Dictionary<ISymbol, MoveInfo>(inStates[i], SymbolEqualityComparer.Default);
            SimulateBlock(cfg, block, state, report: true, context, consumingAttr, consumesSelfAttr, reportedLocations);
        }
    }

    private static void SimulateBlock(
        ControlFlowGraph cfg,
        BasicBlock block,
        Dictionary<ISymbol, MoveInfo> state,
        bool report,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        HashSet<Location>? reportedLocations)
    {
        var aliases = new Dictionary<ISymbol, ISymbol>(SymbolEqualityComparer.Default);
        foreach (IOperation op in block.Operations)
        {
            VisitOperation(cfg, op, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
        }

        if (block.BranchValue is not null)
        {
            VisitOperation(cfg, block.BranchValue, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
        }
    }

    private static void VisitOperation(
        ControlFlowGraph cfg,
        IOperation operation,
        Dictionary<ISymbol, MoveInfo> state,
        Dictionary<ISymbol, ISymbol> aliases,
        bool report,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        HashSet<Location>? reportedLocations)
    {
        switch (operation)
        {
            case ISimpleAssignmentOperation assignment:
                VisitSimpleAssignment(cfg, assignment, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                return;

            case IVariableDeclaratorOperation declarator:
                VisitVariableDeclarator(cfg, declarator, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                return;

            case IInvocationOperation invocation:
                VisitInvocation(cfg, invocation, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                return;

            case IObjectCreationOperation creation:
                VisitObjectCreation(cfg, creation, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                return;

            case ILocalReferenceOperation localRef:
                CheckUse(localRef.Local, localRef.Syntax.GetLocation(), state, report, context, reportedLocations);
                return;

            case IParameterReferenceOperation paramRef:
                CheckUse(paramRef.Parameter, paramRef.Syntax.GetLocation(), state, report, context, reportedLocations);
                return;

            case IFlowAnonymousFunctionOperation flowAnon:
                VisitAnonymousFunction(cfg, flowAnon, state, report, context, reportedLocations);
                return;

            default:
                foreach (IOperation child in operation.ChildOperations)
                {
                    VisitOperation(cfg, child, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
                }

                return;
        }
    }

    private static void VisitSimpleAssignment(
        ControlFlowGraph cfg,
        ISimpleAssignmentOperation assignment,
        Dictionary<ISymbol, MoveInfo> state,
        Dictionary<ISymbol, ISymbol> aliases,
        bool report,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        HashSet<Location>? reportedLocations)
    {
        // Evaluate RHS first so `x = ConsumeAndReturn(x)` checks `x` before reviving it
        VisitOperation(cfg, assignment.Value, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
        ISymbol? assignedSymbol = ConsumingHelperInspector.TryGetTrackedSymbol(assignment.Target);
        if (assignedSymbol is not null)
        {
            state.Remove(assignedSymbol);
            MoveDataflowState.UpdateAlias(assignedSymbol, assignment.Value, aliases);
        }
        else
        {
            // Member or indexer assignment (e.g. `x.Prop = 1`) reads `x`
            VisitOperation(cfg, assignment.Target, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
        }
    }

    private static void VisitVariableDeclarator(
        ControlFlowGraph cfg,
        IVariableDeclaratorOperation declarator,
        Dictionary<ISymbol, MoveInfo> state,
        Dictionary<ISymbol, ISymbol> aliases,
        bool report,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        HashSet<Location>? reportedLocations)
    {
        if (declarator.Initializer is not null)
        {
            VisitOperation(cfg, declarator.Initializer.Value, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
            MoveDataflowState.UpdateAlias(declarator.Symbol, declarator.Initializer.Value, aliases);
        }

        state.Remove(declarator.Symbol);
    }

    private static void VisitInvocation(
        ControlFlowGraph cfg,
        IInvocationOperation invocation,
        Dictionary<ISymbol, MoveInfo> state,
        Dictionary<ISymbol, ISymbol> aliases,
        bool report,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        HashSet<Location>? reportedLocations)
    {
        if (invocation.Instance is not null)
        {
            VisitOperation(cfg, invocation.Instance, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
        }

        VisitArguments(cfg, invocation.Arguments, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);

        // Apply consumption AFTER checking all operands for prior moves
        if (consumesSelfAttr is not null &&
            invocation.Instance is not null &&
            ConsumingHelperInspector.HasAttribute(invocation.TargetMethod, consumesSelfAttr))
        {
            ISymbol? receiver = ConsumingHelperInspector.TryGetTrackedSymbol(ConsumingHelperInspector.UnwrapConversions(invocation.Instance));
            if (receiver is not null)
            {
                string consumer = $"{invocation.TargetMethod.Name}()";
                MoveDataflowState.MarkMoved(receiver, new MoveInfo(MoveState.Moved, invocation.Syntax.GetLocation(), consumer), state, aliases);
            }
        }

        ConsumingHelperInspector.ApplyConsumingArguments(
            invocation.TargetMethod,
            invocation.Arguments,
            context.OperationBlocks.Length > 0 ? context.OperationBlocks[0].SemanticModel : null,
            consumingAttr,
            consumesSelfAttr,
            $"{invocation.TargetMethod.Name}()",
            state,
            aliases);
    }

    private static void VisitObjectCreation(
        ControlFlowGraph cfg,
        IObjectCreationOperation creation,
        Dictionary<ISymbol, MoveInfo> state,
        Dictionary<ISymbol, ISymbol> aliases,
        bool report,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        HashSet<Location>? reportedLocations)
    {
        VisitArguments(cfg, creation.Arguments, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);

        if (creation.Initializer is not null)
        {
            VisitOperation(cfg, creation.Initializer, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
        }

        ConsumingHelperInspector.ApplyConsumingArguments(
            creation.Constructor,
            creation.Arguments,
            context.OperationBlocks.Length > 0 ? context.OperationBlocks[0].SemanticModel : null,
            consumingAttr,
            consumesSelfAttr,
            $"new {creation.Type?.Name ?? "object"}(...)",
            state,
            aliases);
    }

    private static void VisitArguments(
        ControlFlowGraph cfg,
        ImmutableArray<IArgumentOperation> arguments,
        Dictionary<ISymbol, MoveInfo> state,
        Dictionary<ISymbol, ISymbol> aliases,
        bool report,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        HashSet<Location>? reportedLocations)
    {
        foreach (IArgumentOperation arg in arguments)
        {
            if (arg.Parameter?.RefKind == RefKind.Out)
            {
                ISymbol? outSym = ConsumingHelperInspector.TryGetTrackedSymbol(ConsumingHelperInspector.UnwrapConversions(arg.Value));
                if (outSym is not null)
                {
                    state.Remove(outSym);
                    aliases.Remove(outSym);
                }

                continue;
            }

            VisitOperation(cfg, arg.Value, state, aliases, report, context, consumingAttr, consumesSelfAttr, reportedLocations);
        }
    }

    private static void VisitAnonymousFunction(
        ControlFlowGraph cfg,
        IFlowAnonymousFunctionOperation flowAnon,
        Dictionary<ISymbol, MoveInfo> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reportedLocations)
    {
        if (!report)
        {
            return;
        }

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

    private static void VisitClosureReferences(
        IOperation operation,
        Dictionary<ISymbol, MoveInfo> outerState,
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
        Dictionary<ISymbol, MoveInfo> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reportedLocations)
    {
        if (!report || reportedLocations is null)
        {
            return;
        }

        if (!state.TryGetValue(symbol, out MoveInfo info) || info.State == MoveState.Live)
        {
            return;
        }

        if (!reportedLocations.Add(location))
        {
            return;
        }

        DiagnosticDescriptor descriptor = info.State == MoveState.Moved
            ? UseAfterMoveRule
            : UseAfterPossibleMoveRule;

        string moveDetail = MoveDataflowState.FormatMoveDetail(info);
        IEnumerable<Location>? additionalLocations = info.MoveSite is not null ? [info.MoveSite] : null;

        context.ReportDiagnostic(Diagnostic.Create(
            descriptor,
            location,
            additionalLocations: additionalLocations,
            messageArgs: [symbol.Name, moveDetail]));
    }
}
