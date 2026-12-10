using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// Whole-compilation Roslyn diagnostic analyzer (<c>FE0505</c>) detecting static lock-order
/// inversion cycles (potential deadlocks) across <c>lock</c>, <c>Mutex&lt;T&gt;</c>,
/// <c>AsyncMutex&lt;T&gt;</c>, <c>RwLock&lt;T&gt;</c>, <c>AsyncRwLock&lt;T&gt;</c>,
/// <c>System.Threading.Lock</c>, and <c>SemaphoreSlim</c>.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LockOrderDeadlockAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for lock-order inversion cycles that can deadlock.</summary>
    public const string DiagnosticId = FerrousDiagnostics.LockOrderDeadlock;

    private const string HelpUri = "https://github.com/bradwestness/Ferrous/wiki/Concurrency-Analyzers";

    /// <summary>FE0505: Potential deadlock due to inconsistent lock acquisition order.</summary>
    public static readonly DiagnosticDescriptor LockOrderCycleRule = new(
        id: DiagnosticId,
        title: "Potential deadlock due to inconsistent lock acquisition order",
        messageFormat: "acquiring lock '{1}' while holding '{0}' in '{2}()' creates a lock-order cycle with '{3}()'; help: acquire locks in a single consistent global order across all methods",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri,
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(LockOrderCycleRule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            var state = new GraphState(compilationContext.Compilation.Assembly);

            compilationContext.RegisterOperationBlockAction(blockContext =>
            {
                IMethodSymbol? owningMethod = blockContext.OwningSymbol is IMethodSymbol m ? m.OriginalDefinition : null;
                string methodName = blockContext.OwningSymbol.Name;
                var freshLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
                foreach (IOperation block in blockContext.OperationBlocks)
                {
                    CollectFreshLocals(block, freshLocals);
                    CollectEdges(block, [], freshLocals, owningMethod, methodName, state);
                }
            });

            compilationContext.RegisterCompilationEndAction(endContext =>
            {
                ExpandInterproceduralEdges(state);
                ReportCycles(endContext, state.Edges);
            });
        });
    }

    private static void CollectFreshLocals(IOperation operation, HashSet<ILocalSymbol> freshLocals)
    {
        var nonFresh = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        WalkFresh(operation, freshLocals, nonFresh);
        freshLocals.ExceptWith(nonFresh);

        static void WalkFresh(IOperation op, HashSet<ILocalSymbol> fresh, HashSet<ILocalSymbol> nonFresh)
        {
            if (op is IVariableDeclaratorOperation { Initializer.Value: { } initVal } decl)
            {
                if (Unwrap(initVal) is IObjectCreationOperation)
                {
                    fresh.Add(decl.Symbol);
                }
                else
                {
                    nonFresh.Add(decl.Symbol);
                }
            }
            else if (op is ISimpleAssignmentOperation { Target: ILocalReferenceOperation targetLocal } assign)
            {
                if (Unwrap(assign.Value) is IObjectCreationOperation)
                {
                    fresh.Add(targetLocal.Local);
                }
                else
                {
                    nonFresh.Add(targetLocal.Local);
                }
            }

            foreach (IOperation child in op.ChildOperations)
            {
                WalkFresh(child, fresh, nonFresh);
            }
        }
    }

    private static void CollectEdges(
        IOperation operation,
        List<ISymbol> heldLocks,
        HashSet<ILocalSymbol> freshLocals,
        IMethodSymbol? owningMethod,
        string methodName,
        GraphState state)
    {
        switch (operation)
        {
            case ILockOperation lockOp:
                if (ExtractLockSymbol(lockOp.LockedValue) is { } lockTarget)
                {
                    RecordAcquisition(owningMethod, heldLocks, lockTarget, lockOp.LockedValue.Syntax.GetLocation(), methodName, state);
                    heldLocks.Add(lockTarget);
                    CollectEdges(lockOp.Body, heldLocks, freshLocals, owningMethod, methodName, state);
                    heldLocks.RemoveAt(heldLocks.Count - 1);
                    return;
                }

                break;

            case IUsingOperation usingOp:
                if (ExtractUsingLockTarget(usingOp.Resources) is { } usingLock)
                {
                    RecordAcquisition(owningMethod, heldLocks, usingLock, usingOp.Resources!.Syntax.GetLocation(), methodName, state);
                    heldLocks.Add(usingLock);
                    CollectEdges(usingOp.Body, heldLocks, freshLocals, owningMethod, methodName, state);
                    heldLocks.RemoveAt(heldLocks.Count - 1);
                    return;
                }

                break;

            case IBlockOperation blockOp:
                int pushedCount = 0;
                foreach (IOperation stmt in blockOp.Operations)
                {
                    if (stmt is IUsingDeclarationOperation usingDecl
                        && ExtractUsingLockTarget(usingDecl.DeclarationGroup) is { } declLock)
                    {
                        RecordAcquisition(owningMethod, heldLocks, declLock, usingDecl.Syntax.GetLocation(), methodName, state);
                        heldLocks.Add(declLock);
                        pushedCount++;
                        continue;
                    }

                    CollectEdges(stmt, heldLocks, freshLocals, owningMethod, methodName, state);
                }

                if (pushedCount > 0)
                {
                    heldLocks.RemoveRange(heldLocks.Count - pushedCount, pushedCount);
                }

                return;

            case IInvocationOperation inv:
                IMethodSymbol callee = inv.TargetMethod.OriginalDefinition;
                if (SymbolEqualityComparer.Default.Equals(callee.ContainingAssembly, state.CurrentAssembly))
                {
                    bool isFreshReceiver = inv.Instance is not null
                        && Unwrap(inv.Instance) is ILocalReferenceOperation localRecv
                        && freshLocals.Contains(localRecv.Local);

                    if (owningMethod is not null && !SymbolEqualityComparer.Default.Equals(owningMethod, callee) && !isFreshReceiver)
                    {
                        state.CallGraph.Add((owningMethod, callee));
                    }

                    foreach (ISymbol outer in heldLocks)
                    {
                        state.HeldCallSites.Add((outer, callee, inv.Syntax.GetLocation(), methodName, isFreshReceiver));
                    }
                }

                break;

            case IAnonymousFunctionOperation or ILocalFunctionOperation:
                // Nested closures execute independently; start a fresh lock stack.
                foreach (IOperation child in operation.ChildOperations)
                {
                    CollectEdges(child, [], freshLocals, owningMethod: null, methodName, state);
                }

                return;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            CollectEdges(child, heldLocks, freshLocals, owningMethod, methodName, state);
        }
    }

    private static void RecordAcquisition(
        IMethodSymbol? owningMethod,
        List<ISymbol> heldLocks,
        ISymbol acquired,
        Location location,
        string methodName,
        GraphState state)
    {
        if (owningMethod is not null)
        {
            state.MethodLocks.Add((owningMethod, acquired));
        }

        foreach (ISymbol outer in heldLocks)
        {
            if (!SymbolEqualityComparer.Default.Equals(outer, acquired))
            {
                state.Edges.Add(new LockEdge(outer, acquired, location, methodName));
            }
        }
    }

    private static void ExpandInterproceduralEdges(GraphState state)
    {
        var acquiredByMethod = new Dictionary<IMethodSymbol, HashSet<ISymbol>>(SymbolEqualityComparer.Default);
        foreach ((IMethodSymbol caller, ISymbol lockSym) in state.MethodLocks)
        {
            if (!acquiredByMethod.TryGetValue(caller, out HashSet<ISymbol>? set))
            {
                set = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                acquiredByMethod[caller] = set;
            }

            set.Add(lockSym);
        }

        var calls = state.CallGraph.ToArray();
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach ((IMethodSymbol caller, IMethodSymbol callee) in calls)
            {
                if (!acquiredByMethod.TryGetValue(callee, out HashSet<ISymbol>? calleeLocks))
                {
                    continue;
                }

                if (!acquiredByMethod.TryGetValue(caller, out HashSet<ISymbol>? callerLocks))
                {
                    callerLocks = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                    acquiredByMethod[caller] = callerLocks;
                }

                foreach (ISymbol lockSym in calleeLocks)
                {
                    if (callerLocks.Add(lockSym))
                    {
                        changed = true;
                    }
                }
            }
        }

        foreach ((ISymbol heldLock, IMethodSymbol callee, Location location, string callerName, bool isFreshReceiver) in state.HeldCallSites)
        {
            if (!acquiredByMethod.TryGetValue(callee, out HashSet<ISymbol>? calleeLocks))
            {
                continue;
            }

            foreach (ISymbol targetLock in calleeLocks)
            {
                if (isFreshReceiver && !heldLock.IsStatic && !targetLock.IsStatic)
                {
                    continue;
                }

                if (!SymbolEqualityComparer.Default.Equals(heldLock, targetLock))
                {
                    state.Edges.Add(new LockEdge(heldLock, targetLock, location, callerName));
                }
            }
        }
    }

    private static ISymbol? ExtractUsingLockTarget(IOperation? resourceOp)
    {
        if (resourceOp is null)
        {
            return null;
        }

        IOperation? initValue = resourceOp switch
        {
            IVariableDeclarationGroupOperation group => group.Declarations
                .SelectMany(static d => d.Declarators)
                .Select(static d => d.Initializer?.Value)
                .FirstOrDefault(static v => v is not null),
            _ => resourceOp,
        };

        if (initValue is null)
        {
            return null;
        }

        IOperation unwrapped = Unwrap(initValue);
        if (unwrapped is IInvocationOperation inv && inv.Instance is not null && IsLockAcquireMethod(inv.TargetMethod))
        {
            return ExtractLockSymbol(inv.Instance);
        }

        return null;
    }

    private static bool IsLockAcquireMethod(IMethodSymbol method)
    {
        if (method.ContainingType is not INamedTypeSymbol containing)
        {
            return false;
        }

        string meta = ConcurrencyTypeInspector.GetFullMetadataName(containing.OriginalDefinition);
        return (meta, method.Name) switch
        {
            ("Ferrous.Concurrency.Mutex`1", "Lock") => true,
            ("Ferrous.Concurrency.AsyncMutex`1", "LockAsync") => true,
            ("Ferrous.Concurrency.RwLock`1", "Read" or "Write") => true,
            ("Ferrous.Concurrency.AsyncRwLock`1", "ReadAsync" or "WriteAsync") => true,
            ("System.Threading.Lock", "EnterScope") => true,
            _ => false,
        };
    }

    private static ISymbol? ExtractLockSymbol(IOperation operation)
    {
        return Unwrap(operation) switch
        {
            IFieldReferenceOperation field => field.Field,
            IPropertyReferenceOperation prop => prop.Property,
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation param => param.Parameter,
            _ => null,
        };
    }

    private static IOperation Unwrap(IOperation operation)
    {
        IOperation current = operation;
        while (true)
        {
            if (current is IConversionOperation conv)
            {
                current = conv.Operand;
            }
            else if (current is IAwaitOperation awaitOp)
            {
                current = awaitOp.Operation;
            }
            else
            {
                return current;
            }
        }
    }

    private static void ReportCycles(CompilationAnalysisContext context, ConcurrentBag<LockEdge> edgeBag)
    {
        var graph = new Dictionary<ISymbol, List<LockEdge>>(SymbolEqualityComparer.Default);
        foreach (LockEdge edge in edgeBag)
        {
            if (!graph.TryGetValue(edge.From, out List<LockEdge>? list))
            {
                list = [];
                graph[edge.From] = list;
            }

            if (!list.Any(e => SymbolEqualityComparer.Default.Equals(e.To, edge.To)))
            {
                list.Add(edge);
            }
        }

        var reportedPairs = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (LockEdge edge in edgeBag)
        {
            if (TryFindPath(edge.To, edge.From, graph, new HashSet<ISymbol>(SymbolEqualityComparer.Default), out LockEdge? reverseEdge))
            {
                string key = string.CompareOrdinal(edge.From.Name, edge.To.Name) <= 0
                    ? $"{edge.From.Name}::{edge.To.Name}"
                    : $"{edge.To.Name}::{edge.From.Name}";

                if (reportedPairs.Add(key))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        LockOrderCycleRule,
                        edge.Location,
                        additionalLocations: [reverseEdge!.Value.Location],
                        edge.From.Name,
                        edge.To.Name,
                        edge.MethodName,
                        reverseEdge.Value.MethodName));
                }
            }
        }
    }

    private static bool TryFindPath(
        ISymbol current,
        ISymbol target,
        Dictionary<ISymbol, List<LockEdge>> graph,
        HashSet<ISymbol> visited,
        out LockEdge? firstEdge)
    {
        firstEdge = null;
        if (!visited.Add(current) || !graph.TryGetValue(current, out List<LockEdge>? outgoing))
        {
            return false;
        }

        foreach (LockEdge edge in outgoing)
        {
            if (SymbolEqualityComparer.Default.Equals(edge.To, target))
            {
                firstEdge = edge;
                return true;
            }

            if (TryFindPath(edge.To, target, graph, visited, out _))
            {
                firstEdge = edge;
                return true;
            }
        }

        return false;
    }

    private readonly struct LockEdge(ISymbol from, ISymbol to, Location location, string methodName)
    {
        public ISymbol From { get; } = from;

        public ISymbol To { get; } = to;

        public Location Location { get; } = location;

        public string MethodName { get; } = methodName;
    }

    private sealed class GraphState(IAssemblySymbol currentAssembly)
    {
        public IAssemblySymbol CurrentAssembly { get; } = currentAssembly;

        public ConcurrentBag<LockEdge> Edges { get; } = [];

        public ConcurrentBag<(IMethodSymbol Caller, ISymbol Lock)> MethodLocks { get; } = [];

        public ConcurrentBag<(IMethodSymbol Caller, IMethodSymbol Callee)> CallGraph { get; } = [];

        public ConcurrentBag<(ISymbol HeldLock, IMethodSymbol Callee, Location Location, string CallerName, bool IsFreshReceiver)> HeldCallSites { get; } = [];
    }
}
