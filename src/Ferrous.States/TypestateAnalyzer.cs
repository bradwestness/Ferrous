using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.States;

/// <summary>
/// Roslyn diagnostic analyzer that enforces linear typestate protocols declared with
/// <c>[Typestate]</c> and <c>[ConsumesSelf]</c>.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TypestateAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// Diagnostic ID reported when a non-initial <c>[Typestate]</c> type is constructed outside a state transition.
    /// </summary>
    public const string DirectConstructionDiagnosticId = "FE0300";

    /// <summary>
    /// Diagnostic ID reported when a transition method between <c>[Typestate]</c> types omits <c>[ConsumesSelf]</c>.
    /// </summary>
    public const string MissingConsumesSelfDiagnosticId = "FE0301";

    /// <summary>
    /// Diagnostic ID reported when the resulting state of a <c>[ConsumesSelf]</c> transition is discarded.
    /// </summary>
    public const string DiscardedTransitionDiagnosticId = "FE0302";

    /// <summary>
    /// Diagnostic ID reported when a non-terminal <c>[Typestate]</c> local falls out of scope without transitioning,
    /// being consumed, or being returned.
    /// </summary>
    public const string LeakedTypestateDiagnosticId = "FE0303";

    private const string TypestateAttributeName = "Ferrous.TypestateAttribute";
    private const string TerminalStateAttributeName = "Ferrous.TerminalStateAttribute";
    private const string ConsumesSelfAttributeName = "Ferrous.ConsumesSelfAttribute";
    private const string ConsumingAttributeName = "Ferrous.ConsumingAttribute";
    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Typestate-Protocol";

    private static readonly DiagnosticDescriptor DirectConstructionRule = new(
        id: DirectConstructionDiagnosticId,
        title: "Non-initial typestate cannot be constructed directly",
        messageFormat: "cannot construct non-initial typestate '{0}' directly; help: transition from an initial state via a [ConsumesSelf] method, or mark '{0}' with [Typestate(IsInitial = true)] if it is an entry state",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Mark entry states with [Typestate(IsInitial = true)]. Non-initial states must be produced by [ConsumesSelf] transition methods to preserve protocol ordering.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor MissingConsumesSelfRule = new(
        id: MissingConsumesSelfDiagnosticId,
        title: "Typestate transition should be annotated with [ConsumesSelf]",
        messageFormat: "typestate transition '{1}.{0}()' returns '{2}' without consuming 'this'; help: add [ConsumesSelf] so callers cannot reuse the stale '{1}' instance",
        category: "Design",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Annotate typestate transition methods with [ConsumesSelf] so Ferrous.Ownership prevents callers from reusing the stale state instance.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor DiscardedTransitionRule = new(
        id: DiscardedTransitionDiagnosticId,
        title: "Typestate transition result must be captured",
        messageFormat: "unused typestate '{0}' returned by consuming transition '{1}()'; help: capture the new state (such as 'var next = ...') or explicitly discard it with '_ = ...'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Capture the new state returned by a [ConsumesSelf] transition method, or explicitly discard it with '_ = ...'.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor LeakedTypestateRule = new(
        id: LeakedTypestateDiagnosticId,
        title: "Non-terminal typestate dropped without transitioning",
        messageFormat: "non-terminal typestate '{0}' of type '{1}' falls out of scope without transitioning or being consumed; help: transition it via a [ConsumesSelf] method, pass it to a [Consuming] parameter, return it, or mark '{1}' with [Typestate(IsTerminal = true)]",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A non-terminal [Typestate] local variable must be transitioned, consumed, or returned before leaving scope.",
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DirectConstructionRule, MissingConsumesSelfRule, DiscardedTransitionRule, LeakedTypestateRule];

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
            INamedTypeSymbol? typestateAttr = compilationContext.Compilation.GetTypeByMetadataName(TypestateAttributeName);
            INamedTypeSymbol? terminalStateAttr = compilationContext.Compilation.GetTypeByMetadataName(TerminalStateAttributeName);
            INamedTypeSymbol? consumesSelfAttr = compilationContext.Compilation.GetTypeByMetadataName(ConsumesSelfAttributeName);
            INamedTypeSymbol? consumingAttr = compilationContext.Compilation.GetTypeByMetadataName(ConsumingAttributeName);

            if (typestateAttr is null || consumesSelfAttr is null)
            {
                return;
            }

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeObjectCreation(opContext, typestateAttr, consumesSelfAttr),
                OperationKind.ObjectCreation);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeExpressionStatement(opContext, typestateAttr, consumesSelfAttr),
                OperationKind.ExpressionStatement);

            compilationContext.RegisterSymbolAction(
                symbolContext => AnalyzeMethod(symbolContext, typestateAttr, consumesSelfAttr),
                SymbolKind.Method);

            compilationContext.RegisterOperationBlockAction(
                blockContext => AnalyzeTypestateLeaks(blockContext, typestateAttr, terminalStateAttr, consumesSelfAttr, consumingAttr));
        });
    }

    private static void AnalyzeObjectCreation(
        OperationAnalysisContext context,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol consumesSelfAttr)
    {
        var creation = (IObjectCreationOperation)context.Operation;
        if (creation.Type is null || !TryGetTypestateInfo(creation.Type, typestateAttr, out bool isInitial) || isInitial)
        {
            return;
        }

        ISymbol containingSymbol = context.ContainingSymbol;

        // Allowed inside the target typestate type itself or inside a [ConsumesSelf] transition method
        if (SymbolEqualityComparer.Default.Equals(containingSymbol.ContainingType, creation.Type))
        {
            return;
        }

        if (containingSymbol is IMethodSymbol method && HasAttribute(method, consumesSelfAttr))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DirectConstructionRule,
            creation.Syntax.GetLocation(),
            creation.Type.Name));
    }

    private static void AnalyzeMethod(
        SymbolAnalysisContext context,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol consumesSelfAttr)
    {
        var method = (IMethodSymbol)context.Symbol;
        if (method.IsStatic || method.MethodKind != MethodKind.Ordinary)
        {
            return;
        }

        INamedTypeSymbol? containingType = method.ContainingType;
        if (containingType is null || !TryGetTypestateInfo(containingType, typestateAttr, out _))
        {
            return;
        }

        if (!TryGetTypestateInfo(method.ReturnType, typestateAttr, out _))
        {
            return;
        }

        if (SymbolEqualityComparer.Default.Equals(containingType, method.ReturnType))
        {
            return;
        }

        if (HasAttribute(method, consumesSelfAttr))
        {
            return;
        }

        Location location = method.Locations.Length > 0 ? method.Locations[0] : Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            MissingConsumesSelfRule,
            location,
            method.Name,
            containingType.Name,
            method.ReturnType.Name));
    }

    private static void AnalyzeExpressionStatement(
        OperationAnalysisContext context,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol consumesSelfAttr)
    {
        var statement = (IExpressionStatementOperation)context.Operation;
        IOperation expr = statement.Operation;
        while (expr is IConversionOperation conv)
        {
            expr = conv.Operand;
        }

        if (expr is not IInvocationOperation invocation)
        {
            return;
        }

        if (!HasAttribute(invocation.TargetMethod, consumesSelfAttr))
        {
            return;
        }

        if (!TryGetTypestateInfo(invocation.TargetMethod.ReturnType, typestateAttr, out _))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiscardedTransitionRule,
            statement.Syntax.GetLocation(),
            invocation.TargetMethod.ReturnType.Name,
            invocation.TargetMethod.Name));
    }

    private static void AnalyzeTypestateLeaks(
        OperationBlockAnalysisContext context,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol? terminalStateAttr,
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

            AnalyzeLeakCfg(cfg, context, typestateAttr, terminalStateAttr, consumesSelfAttr, consumingAttr);
        }
    }

    private static void AnalyzeLeakCfg(
        ControlFlowGraph cfg,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol? terminalStateAttr,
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
                    ProcessLeakOperation(op, state, declLocations, typestateAttr, terminalStateAttr, consumesSelfAttr, consumingAttr);
                }

                if (block.BranchValue is not null)
                {
                    ProcessLeakOperation(block.BranchValue, state, declLocations, typestateAttr, terminalStateAttr, consumesSelfAttr, consumingAttr);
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
                    LeakedTypestateRule,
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
        INamedTypeSymbol? terminalStateAttr,
        INamedTypeSymbol consumesSelfAttr,
        INamedTypeSymbol? consumingAttr)
    {
        switch (operation)
        {
            case ISimpleAssignmentOperation assign:
                ProcessLeakOperation(assign.Value, live, declLocations, typestateAttr, terminalStateAttr, consumesSelfAttr, consumingAttr);

                // Storing a tracked local into a field/property/other variable transfers ownership.
                if (ExtractLocal(assign.Value) is { } movedLocal)
                {
                    live.Remove(movedLocal);
                }

                if (assign.Target is ILocalReferenceOperation targetLocal
                    && IsNonTerminalTypestate(targetLocal.Local.Type, typestateAttr, terminalStateAttr, consumesSelfAttr))
                {
                    live.Add(targetLocal.Local);
                    declLocations[targetLocal.Local] = targetLocal.Syntax.GetLocation();
                }

                return;

            case IInvocationOperation invocation:
                if (invocation.Instance is not null)
                {
                    ProcessLeakOperation(invocation.Instance, live, declLocations, typestateAttr, terminalStateAttr, consumesSelfAttr, consumingAttr);
                    if (HasAttribute(invocation.TargetMethod, consumesSelfAttr)
                        && ExtractLocal(invocation.Instance) is { } receiverLocal)
                    {
                        live.Remove(receiverLocal);
                    }
                }

                foreach (IArgumentOperation arg in invocation.Arguments)
                {
                    ProcessLeakOperation(arg.Value, live, declLocations, typestateAttr, terminalStateAttr, consumesSelfAttr, consumingAttr);
                    if (consumingAttr is not null
                        && arg.Parameter is not null
                        && HasAttribute(arg.Parameter, consumingAttr)
                        && ExtractLocal(arg.Value) is { } consumedArg)
                    {
                        live.Remove(consumedArg);
                    }
                }

                return;

            case IReturnOperation ret when ret.ReturnedValue is not null:
                ProcessLeakOperation(ret.ReturnedValue, live, declLocations, typestateAttr, terminalStateAttr, consumesSelfAttr, consumingAttr);
                if (ExtractLocal(ret.ReturnedValue) is { } retLocal)
                {
                    live.Remove(retLocal);
                }

                return;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            ProcessLeakOperation(child, live, declLocations, typestateAttr, terminalStateAttr, consumesSelfAttr, consumingAttr);
        }
    }

    private static bool IsNonTerminalTypestate(
        ITypeSymbol type,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol? terminalStateAttr,
        INamedTypeSymbol consumesSelfAttr)
    {
        if (!TryGetTypestateInfo(type, typestateAttr, out _, out bool isTerminal))
        {
            return false;
        }

        if (isTerminal || (terminalStateAttr is not null && HasAttribute(type, terminalStateAttr)))
        {
            return false;
        }

        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IMethodSymbol method && !method.IsStatic && HasAttribute(method, consumesSelfAttr))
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

    private static bool TryGetTypestateInfo(ISymbol symbol, INamedTypeSymbol typestateAttr, out bool isInitial)
        => TryGetTypestateInfo(symbol, typestateAttr, out isInitial, out _);

    private static bool TryGetTypestateInfo(ISymbol symbol, INamedTypeSymbol typestateAttr, out bool isInitial, out bool isTerminal)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, typestateAttr))
            {
                isInitial = false;
                isTerminal = false;
                foreach (KeyValuePair<string, TypedConstant> namedArg in attr.NamedArguments)
                {
                    if (namedArg.Key == "IsInitial" && namedArg.Value.Value is bool initialFlag)
                    {
                        isInitial = initialFlag;
                    }
                    else if (namedArg.Key == "IsTerminal" && namedArg.Value.Value is bool terminalFlag)
                    {
                        isTerminal = terminalFlag;
                    }
                }

                return true;
            }
        }

        isInitial = false;
        isTerminal = false;
        return false;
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
}
