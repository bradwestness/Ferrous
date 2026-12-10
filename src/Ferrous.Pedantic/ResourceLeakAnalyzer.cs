using System.Collections.Immutable;
using Ferrous.Pedantic.Checkers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// CFG-based Roslyn analyzer (<c>FE0419</c>) detecting un-disposed <c>ScopeGuard</c> or
/// locally created <c>IDisposable</c> handles that leak on normal exit or early-return paths.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ResourceLeakAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for a locally created <c>ScopeGuard</c> or <c>IDisposable</c> that leaks on exit or early return.</summary>
    public const string ResourceLeakDiagnosticId = FerrousDiagnostics.ResourceLeak;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor ResourceLeakRule = new(
        id: ResourceLeakDiagnosticId,
        title: "Resource may leak without being disposed",
        messageFormat: "disposable local '{0}' of type '{1}' may leave scope without being disposed; help: declare it with 'using var' or ensure 'Dispose()' runs on all exit paths",
        category: "Reliability",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [ResourceLeakRule];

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
            Compilation compilation = compilationContext.Compilation;
            INamedTypeSymbol? iDisposable = compilation.GetTypeByMetadataName("System.IDisposable");
            INamedTypeSymbol? iAsyncDisposable = compilation.GetTypeByMetadataName("System.IAsyncDisposable");
            INamedTypeSymbol? scopeGuard = compilation.GetTypeByMetadataName("Ferrous.Guard.ScopeGuard");
            INamedTypeSymbol? scopeGuardT = compilation.GetTypeByMetadataName("Ferrous.Guard.ScopeGuard`1");
            INamedTypeSymbol? consumingAttr = compilation.GetTypeByMetadataName("Ferrous.ConsumingAttribute");

            if (iDisposable is null && iAsyncDisposable is null && scopeGuard is null)
            {
                return;
            }

            compilationContext.RegisterOperationBlockAction(
                blockContext => AnalyzeOperationBlock(blockContext, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, consumingAttr));
        });
    }

    private static void AnalyzeOperationBlock(
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? iDisposable,
        INamedTypeSymbol? iAsyncDisposable,
        INamedTypeSymbol? scopeGuard,
        INamedTypeSymbol? scopeGuardT,
        INamedTypeSymbol? consumingAttr)
    {
        foreach (IOperation root in context.OperationBlocks)
        {
            IOperation top = root;
            while (top.Parent is not null)
            {
                top = top.Parent;
            }

            var usingLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            CollectUsingLocals(top, usingLocals);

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

            AnalyzeCfg(cfg, usingLocals, context, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, consumingAttr);
        }
    }

    private static void CollectUsingLocals(IOperation op, HashSet<ILocalSymbol> usingLocals)
    {
        if (op is IUsingDeclarationOperation usingDecl)
        {
            foreach (IVariableDeclaratorOperation decl in usingDecl.DeclarationGroup.Declarations.SelectMany(static d => d.Declarators))
            {
                usingLocals.Add(decl.Symbol);
            }
        }
        else if (op is IUsingOperation usingOp)
        {
            if (usingOp.Resources is IVariableDeclarationGroupOperation group)
            {
                foreach (IVariableDeclaratorOperation decl in group.Declarations.SelectMany(static d => d.Declarators))
                {
                    usingLocals.Add(decl.Symbol);
                }
            }
            else if (usingOp.Resources is not null && Unwrap(usingOp.Resources) is ILocalReferenceOperation usedRef)
            {
                usingLocals.Add(usedRef.Local);
            }
        }

        foreach (IOperation child in op.ChildOperations)
        {
            CollectUsingLocals(child, usingLocals);
        }
    }

    private static void AnalyzeCfg(
        ControlFlowGraph cfg,
        HashSet<ILocalSymbol> usingLocals,
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? iDisposable,
        INamedTypeSymbol? iAsyncDisposable,
        INamedTypeSymbol? scopeGuard,
        INamedTypeSymbol? scopeGuardT,
        INamedTypeSymbol? consumingAttr)
    {
        int blockCount = cfg.Blocks.Length;
        var inStates = new HashSet<ILocalSymbol>[blockCount];
        var outStates = new HashSet<ILocalSymbol>[blockCount];
        var declLocations = new Dictionary<ILocalSymbol, Location>(SymbolEqualityComparer.Default);
        var overwrittenLeaks = new Dictionary<ILocalSymbol, Location>(SymbolEqualityComparer.Default);
        Dictionary<CaptureId, ILocalSymbol> flowCaptures = ResourceLeakBranchHelper.CollectFlowCaptures(cfg);
        HashSet<ILocalSymbol> externalAliases = ResourceLeakBranchHelper.CollectExternalCollectionAliases(cfg);
        var fallOutStates = new HashSet<ILocalSymbol>[blockCount];
        var condOutStates = new HashSet<ILocalSymbol>[blockCount];
        var predEdges = new List<(int Pred, bool IsConditional)>[blockCount];
        for (int i = 0; i < blockCount; i++)
        {
            inStates[i] = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            outStates[i] = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            fallOutStates[i] = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            condOutStates[i] = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            predEdges[i] = [];
        }

        for (int i = 0; i < blockCount; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            if (block.FallThroughSuccessor?.Destination is { } fall)
            {
                predEdges[fall.Ordinal].Add((i, false));
            }

            if (block.ConditionalSuccessor?.Destination is { } cond)
            {
                predEdges[cond.Ordinal].Add((i, true));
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
                foreach ((int pred, bool isCond) in predEdges[i])
                {
                    state.UnionWith(isCond ? condOutStates[pred] : fallOutStates[pred]);
                }

                inStates[i] = new HashSet<ILocalSymbol>(state, SymbolEqualityComparer.Default);

                foreach (IOperation op in block.Operations)
                {
                    ProcessOperation(op, state, usingLocals, declLocations, overwrittenLeaks, flowCaptures, externalAliases, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, consumingAttr, context);
                }

                if (block.BranchValue is not null)
                {
                    ProcessOperation(block.BranchValue, state, usingLocals, declLocations, overwrittenLeaks, flowCaptures, externalAliases, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, consumingAttr, context);
                }

                (HashSet<ILocalSymbol> fallState, HashSet<ILocalSymbol> condState) =
                    ResourceLeakBranchHelper.ComputeBranchOutStates(block, state, cfg, flowCaptures, op => ResourceLeakBranchHelper.ExtractLocal(op, flowCaptures));
                if (!state.SetEquals(outStates[i])
                    || !fallState.SetEquals(fallOutStates[i])
                    || !condState.SetEquals(condOutStates[i]))
                {
                    outStates[i] = state;
                    fallOutStates[i] = fallState;
                    condOutStates[i] = condState;
                    changed = true;
                }
            }
        }
        ReportLeaks(cfg, inStates, fallOutStates, declLocations, overwrittenLeaks, context);
    }

    private static void ReportLeaks(
        ControlFlowGraph cfg,
        HashSet<ILocalSymbol>[] inStates,
        HashSet<ILocalSymbol>[] fallOutStates,
        Dictionary<ILocalSymbol, Location> declLocations,
        Dictionary<ILocalSymbol, Location> overwrittenLeaks,
        OperationBlockAnalysisContext context)
    {
        var reported = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        for (int i = 0; i < cfg.Blocks.Length; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            bool isExit = block.Kind == BasicBlockKind.Exit
                || block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return;
            if (!isExit)
            {
                continue;
            }

            HashSet<ILocalSymbol> liveAtExit = block.Kind == BasicBlockKind.Exit ? inStates[i] : fallOutStates[i];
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
                    ResourceLeakRule,
                    loc,
                    leaked.Name,
                    leaked.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
            }
        }

        foreach (KeyValuePair<ILocalSymbol, Location> kvp in overwrittenLeaks)
        {
            if (!reported.Add(kvp.Key))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                ResourceLeakRule,
                kvp.Value,
                kvp.Key.Name,
                kvp.Key.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        }
    }

    private static void ProcessOperation(
        IOperation operation,
        HashSet<ILocalSymbol> live,
        HashSet<ILocalSymbol> usingLocals,
        Dictionary<ILocalSymbol, Location> declLocations,
        Dictionary<ILocalSymbol, Location> overwrittenLeaks,
        Dictionary<CaptureId, ILocalSymbol> flowCaptures,
        HashSet<ILocalSymbol> externalAliases,
        INamedTypeSymbol? iDisposable,
        INamedTypeSymbol? iAsyncDisposable,
        INamedTypeSymbol? scopeGuard,
        INamedTypeSymbol? scopeGuardT,
        INamedTypeSymbol? consumingAttr,
        OperationBlockAnalysisContext context)
    {
        switch (operation)
        {
            case ISimpleAssignmentOperation assign:
                ProcessOperation(assign.Value, live, usingLocals, declLocations, overwrittenLeaks, flowCaptures, externalAliases, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, consumingAttr, context);
                // Transferring to a field, property, or another variable hands off ownership.
                if (ResourceLeakBranchHelper.ExtractLocal(assign.Value, flowCaptures) is { } transferred)
                {
                    live.Remove(transferred);
                }

                if (assign.Target is ILocalReferenceOperation targetLocal
                    && !usingLocals.Contains(targetLocal.Local))
                {
                    if (live.Contains(targetLocal.Local))
                    {
                        overwrittenLeaks[targetLocal.Local] = targetLocal.Syntax.GetLocation();
                        live.Remove(targetLocal.Local);
                    }

                    if (IsTrackedCreation(assign.Value, targetLocal.Local.Type, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, context))
                    {
                        live.Add(targetLocal.Local);
                        declLocations[targetLocal.Local] = targetLocal.Syntax.GetLocation();
                    }
                }

                return;

            case IInvocationOperation invocation:
                ProcessInvocation(invocation, live, usingLocals, declLocations, overwrittenLeaks, flowCaptures, externalAliases, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, consumingAttr, context);
                return;

            case IObjectCreationOperation creation:
                // If passed into a wrapper (e.g., new StreamReader(stream)) without leaveOpen: true, treat as ownership transfer
                bool leavesOpen = creation.Arguments.Any(static a =>
                    a.Parameter?.Name == "leaveOpen" && a.Value.ConstantValue is { HasValue: true, Value: true });
                foreach (IArgumentOperation arg in creation.Arguments)
                {
                    ProcessOperation(arg.Value, live, usingLocals, declLocations, overwrittenLeaks, flowCaptures, externalAliases, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, consumingAttr, context);
                    if (!leavesOpen && ResourceLeakBranchHelper.ExtractLocal(arg.Value, flowCaptures) is { } wrappedLocal)
                    {
                        live.Remove(wrappedLocal);
                    }
                }

                return;

            case IReturnOperation ret when ret.ReturnedValue is not null:
                ProcessOperation(ret.ReturnedValue, live, usingLocals, declLocations, overwrittenLeaks, flowCaptures, externalAliases, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, consumingAttr, context);
                if (ResourceLeakBranchHelper.ExtractLocal(ret.ReturnedValue, flowCaptures) is { } retLocal)
                {
                    live.Remove(retLocal);
                }

                return;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            ProcessOperation(child, live, usingLocals, declLocations, overwrittenLeaks, flowCaptures, externalAliases, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, consumingAttr, context);
        }
    }

    private static void ProcessInvocation(
        IInvocationOperation invocation,
        HashSet<ILocalSymbol> live,
        HashSet<ILocalSymbol> usingLocals,
        Dictionary<ILocalSymbol, Location> declLocations,
        Dictionary<ILocalSymbol, Location> overwrittenLeaks,
        Dictionary<CaptureId, ILocalSymbol> flowCaptures,
        HashSet<ILocalSymbol> externalAliases,
        INamedTypeSymbol? iDisposable,
        INamedTypeSymbol? iAsyncDisposable,
        INamedTypeSymbol? scopeGuard,
        INamedTypeSymbol? scopeGuardT,
        INamedTypeSymbol? consumingAttr,
        OperationBlockAnalysisContext context)
    {
        if (invocation.Instance is not null)
        {
            ProcessOperation(invocation.Instance, live, usingLocals, declLocations, overwrittenLeaks, flowCaptures, externalAliases, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, consumingAttr, context);
            if (invocation.TargetMethod.Name is "Dispose" or "DisposeAsync" or "Close"
                && ResourceLeakBranchHelper.ExtractLocal(invocation.Instance, flowCaptures) is { } disposedLocal)
            {
                live.Remove(disposedLocal);
            }
        }

        bool externalCollectionTransfer = ResourceLeakBranchHelper.IsExternalCollectionTransfer(invocation, externalAliases);
        foreach (IArgumentOperation arg in invocation.Arguments)
        {
            ProcessOperation(arg.Value, live, usingLocals, declLocations, overwrittenLeaks, flowCaptures, externalAliases, iDisposable, iAsyncDisposable, scopeGuard, scopeGuardT, consumingAttr, context);
            if (arg.Parameter is not null && ResourceLeakBranchHelper.ExtractLocal(arg.Value, flowCaptures) is { } passedLocal)
            {
                bool consumedByAttr = consumingAttr is not null && HasAttribute(arg.Parameter, consumingAttr);
                if (consumedByAttr
                    || externalCollectionTransfer
                    || (live.Contains(passedLocal)
                        && InterproceduralHelper.CalleeDisposesOrStoresParameter(
                            invocation.TargetMethod,
                            arg.Parameter.Ordinal,
                            context.Compilation,
                            context.CancellationToken)))
                {
                    live.Remove(passedLocal);
                }
            }
        }
    }

    private static bool IsTrackedCreation(
        IOperation value,
        ITypeSymbol localType,
        INamedTypeSymbol? iDisposable,
        INamedTypeSymbol? iAsyncDisposable,
        INamedTypeSymbol? scopeGuard,
        INamedTypeSymbol? scopeGuardT,
        OperationBlockAnalysisContext context)
    {
        IOperation unwrapped = Unwrap(value);

        // Always track ScopeGuard / ScopeGuard<T>, MemoryHandle, and IMemoryOwner<T> (including factory calls like .Pin() / .Rent())
        if (localType is INamedTypeSymbol named)
        {
            if ((scopeGuard is not null && SymbolEqualityComparer.Default.Equals(named, scopeGuard))
                || (scopeGuardT is not null && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, scopeGuardT)))
            {
                return true;
            }

            string origName = named.OriginalDefinition.ToDisplayString();
            if (origName is "System.Buffers.MemoryHandle" or "System.Buffers.IMemoryOwner<T>")
            {
                return true;
            }
        }

        // Track locally constructed IDisposable or IAsyncDisposable instances (new Foo()) excluding Task/ValueTask
        bool isDisposable = (iDisposable is not null && Implements(localType, iDisposable))
            || (iAsyncDisposable is not null && Implements(localType, iAsyncDisposable));
        if (unwrapped is IObjectCreationOperation && isDisposable)
        {
            string fullName = localType.OriginalDefinition.ToDisplayString();
            if (fullName is "System.Threading.Tasks.Task"
                or "System.Threading.Tasks.Task<TResult>"
                or "System.Threading.Tasks.ValueTask"
                or "System.Threading.Tasks.ValueTask<TResult>")
            {
                return false;
            }

            if (NoopDisposeChecker.IsNoopDisposableType(
                unwrapped.Type ?? localType,
                iDisposable,
                iAsyncDisposable,
                context.Compilation,
                context.CancellationToken))
            {
                return false;
            }

            return true;
        }

        return ResourceLeakBranchHelper.IsHttpClientResponseCreation(value, localType);
    }

    private static bool Implements(ITypeSymbol type, INamedTypeSymbol iface)
    {
        if (SymbolEqualityComparer.Default.Equals(type, iface))
        {
            return true;
        }

        foreach (INamedTypeSymbol implemented in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(implemented, iface))
            {
                return true;
            }
        }

        return false;
    }

    private static IOperation Unwrap(IOperation operation)
    {
        IOperation current = operation;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current;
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
