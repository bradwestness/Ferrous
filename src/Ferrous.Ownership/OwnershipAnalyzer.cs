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
            AddBranchPredecessors(block.FallThroughSuccessor, i, predecessors);
            AddBranchPredecessors(block.ConditionalSuccessor, i, predecessors);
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

                Dictionary<ISymbol, MoveInfo> merged = MergePredecessors(predecessors[i], outStates, cfg);
                inStates[i] = merged;

                var state = new Dictionary<ISymbol, MoveInfo>(merged, SymbolEqualityComparer.Default);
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

            var state = new Dictionary<ISymbol, MoveInfo>(inStates[i], SymbolEqualityComparer.Default);
            SimulateBlock(cfg, block, state, report: true, context, consumingAttr, consumesSelfAttr, reportedLocations);
        }
    }

    private static void AddBranchPredecessors(ControlFlowBranch? branch, int sourceOrdinal, List<int>[] predecessors)
    {
        if (branch is null)
        {
            return;
        }

        if (branch.Destination is BasicBlock dest)
        {
            predecessors[dest.Ordinal].Add(sourceOrdinal);
        }

        foreach (ControlFlowRegion finallyRegion in branch.FinallyRegions)
        {
            if (finallyRegion.FirstBlockOrdinal >= 0 && finallyRegion.FirstBlockOrdinal < predecessors.Length)
            {
                predecessors[finallyRegion.FirstBlockOrdinal].Add(sourceOrdinal);
            }
        }
    }

    private static Dictionary<ISymbol, MoveInfo> MergePredecessors(
        List<int> predOrdinals,
        Dictionary<ISymbol, MoveInfo>[] outStates,
        ControlFlowGraph cfg)
    {
        var result = new Dictionary<ISymbol, MoveInfo>(SymbolEqualityComparer.Default);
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
            MoveInfo? combined = null;
            foreach (int p in reachablePreds)
            {
                MoveInfo predState = outStates[p].TryGetValue(sym, out MoveInfo info) ? info : MoveInfo.Live;
                combined = combined is null ? predState : Join(combined.Value, predState);
            }

            if (combined is not null && combined.Value.State != MoveState.Live)
            {
                result[sym] = combined.Value;
            }
        }

        return result;
    }

    private static MoveInfo Join(MoveInfo a, MoveInfo b)
    {
        MoveState joinedState = a.State == b.State ? a.State : MoveState.MaybeMoved;
        Location? moveSite = a.MoveSite ?? b.MoveSite;
        string? consumer = a.ConsumerName ?? b.ConsumerName;
        return new MoveInfo(joinedState, moveSite, consumer);
    }

    private static bool StatesEqual(Dictionary<ISymbol, MoveInfo> a, Dictionary<ISymbol, MoveInfo> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<ISymbol, MoveInfo> kvp in a)
        {
            if (!b.TryGetValue(kvp.Key, out MoveInfo other) || other.State != kvp.Value.State)
            {
                return false;
            }
        }

        return true;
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
        ISymbol? assignedSymbol = TryGetTrackedSymbol(assignment.Target);
        if (assignedSymbol is not null)
        {
            state.Remove(assignedSymbol);
            UpdateAlias(assignedSymbol, assignment.Value, aliases);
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
            UpdateAlias(declarator.Symbol, declarator.Initializer.Value, aliases);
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
            HasAttribute(invocation.TargetMethod, consumesSelfAttr))
        {
            ISymbol? receiver = TryGetTrackedSymbol(UnwrapConversions(invocation.Instance));
            if (receiver is not null)
            {
                string consumer = $"{invocation.TargetMethod.Name}()";
                MarkMoved(receiver, new MoveInfo(MoveState.Moved, invocation.Syntax.GetLocation(), consumer), state, aliases);
            }
        }

        ApplyConsumingArguments(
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

        ApplyConsumingArguments(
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
                ISymbol? outSym = TryGetTrackedSymbol(UnwrapConversions(arg.Value));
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

    private static void ApplyConsumingArguments(
        IMethodSymbol? targetMethod,
        ImmutableArray<IArgumentOperation> arguments,
        SemanticModel? semanticModel,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        string consumer,
        Dictionary<ISymbol, MoveInfo> state,
        Dictionary<ISymbol, ISymbol> aliases)
    {
        if (consumingAttr is null && consumesSelfAttr is null)
        {
            return;
        }

        foreach (IArgumentOperation arg in arguments)
        {
            if (arg.Parameter is null)
            {
                continue;
            }

            bool isDirectlyConsuming = consumingAttr is not null && HasAttribute(arg.Parameter, consumingAttr);
            bool isTransitivelyConsuming = !isDirectlyConsuming
                && targetMethod is not null
                && semanticModel is not null
                && HelperConsumesParameter(
                    targetMethod.OriginalDefinition,
                    arg.Parameter.Ordinal,
                    semanticModel,
                    consumingAttr,
                    consumesSelfAttr,
                    new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default),
                    depth: 0);

            if (isDirectlyConsuming || isTransitivelyConsuming)
            {
                ISymbol? argSym = TryGetTrackedSymbol(UnwrapConversions(arg.Value));
                if (argSym is not null)
                {
                    MarkMoved(argSym, new MoveInfo(MoveState.Moved, arg.Syntax.GetLocation(), consumer), state, aliases);
                }
            }
        }
    }

    private static bool HelperConsumesParameter(
        IMethodSymbol method,
        int paramOrdinal,
        SemanticModel semanticModel,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        HashSet<IMethodSymbol> visited,
        int depth)
    {
        if (depth > 4 || paramOrdinal < 0 || paramOrdinal >= method.Parameters.Length
            || method.DeclaringSyntaxReferences.Length == 0 || !visited.Add(method))
        {
            return false;
        }

        IParameterSymbol param = method.Parameters[paramOrdinal];
        foreach (SyntaxReference syntaxRef in method.DeclaringSyntaxReferences)
        {
            SyntaxNode decl = syntaxRef.GetSyntax();
            if (decl.SyntaxTree != semanticModel.SyntaxTree)
            {
                continue;
            }

            foreach (Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax call in decl.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>())
            {
                if (semanticModel.GetOperation(call) is not IInvocationOperation inv)
                {
                    continue;
                }

                if (consumesSelfAttr is not null
                    && inv.Instance is not null
                    && HasAttribute(inv.TargetMethod, consumesSelfAttr)
                    && SymbolEqualityComparer.Default.Equals(TryGetTrackedSymbol(UnwrapConversions(inv.Instance)), param))
                {
                    return true;
                }

                foreach (IArgumentOperation innerArg in inv.Arguments)
                {
                    if (innerArg.Parameter is null
                        || !SymbolEqualityComparer.Default.Equals(TryGetTrackedSymbol(UnwrapConversions(innerArg.Value)), param))
                    {
                        continue;
                    }

                    if ((consumingAttr is not null && HasAttribute(innerArg.Parameter, consumingAttr))
                        || HelperConsumesParameter(
                            inv.TargetMethod.OriginalDefinition,
                            innerArg.Parameter.Ordinal,
                            semanticModel,
                            consumingAttr,
                            consumesSelfAttr,
                            visited,
                            depth + 1))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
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

    private static void UpdateAlias(ISymbol target, IOperation value, Dictionary<ISymbol, ISymbol> aliases)
    {
        ISymbol? source = TryGetTrackedSymbol(UnwrapConversions(value));
        if (source is not null && !SymbolEqualityComparer.Default.Equals(source, target))
        {
            ISymbol root = aliases.TryGetValue(source, out ISymbol? existingRoot) ? existingRoot : source;
            aliases[target] = root;
        }
        else
        {
            aliases.Remove(target);
        }
    }

    private static void MarkMoved(
        ISymbol symbol,
        MoveInfo info,
        Dictionary<ISymbol, MoveInfo> state,
        Dictionary<ISymbol, ISymbol> aliases)
    {
        ISymbol root = aliases.TryGetValue(symbol, out ISymbol? existingRoot) ? existingRoot : symbol;
        state[symbol] = info;
        state[root] = info;

        foreach (KeyValuePair<ISymbol, ISymbol> kvp in aliases)
        {
            if (SymbolEqualityComparer.Default.Equals(kvp.Value, root))
            {
                state[kvp.Key] = info;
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

        string moveDetail = FormatMoveDetail(info);
        IEnumerable<Location>? additionalLocations = info.MoveSite is not null ? [info.MoveSite] : null;

        context.ReportDiagnostic(Diagnostic.Create(
            descriptor,
            location,
            additionalLocations: additionalLocations,
            messageArgs: [symbol.Name, moveDetail]));
    }

    private static string FormatMoveDetail(MoveInfo info)
    {
        string verb = info.State == MoveState.Moved ? "value moved" : "value may have been moved";
        string consumer = string.IsNullOrEmpty(info.ConsumerName) ? string.Empty : $" into '{info.ConsumerName}'";
        string linePart = string.Empty;

        if (info.MoveSite is not null && info.MoveSite.IsInSource)
        {
            int line = info.MoveSite.GetLineSpan().StartLinePosition.Line + 1;
            linePart = $" at line {line}";
        }

        string branchSuffix = info.State == MoveState.MaybeMoved
            ? " on another branch or loop iteration"
            : string.Empty;

        return $"{verb}{consumer}{linePart}{branchSuffix}";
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

    private readonly struct MoveInfo
    {
        public static readonly MoveInfo Live = new(MoveState.Live, null, null);

        public MoveInfo(MoveState state, Location? moveSite, string? consumerName)
        {
            State = state;
            MoveSite = moveSite;
            ConsumerName = consumerName;
        }

        public MoveState State { get; }

        public Location? MoveSite { get; }

        public string? ConsumerName { get; }
    }
}
