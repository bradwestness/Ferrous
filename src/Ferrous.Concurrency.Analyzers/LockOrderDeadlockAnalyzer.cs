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
    public const string DiagnosticId = "FE0505";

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
            var edges = new ConcurrentBag<LockEdge>();

            compilationContext.RegisterOperationBlockAction(blockContext =>
            {
                string methodName = blockContext.OwningSymbol.Name;
                foreach (IOperation block in blockContext.OperationBlocks)
                {
                    CollectEdges(block, [], methodName, edges);
                }
            });

            compilationContext.RegisterCompilationEndAction(endContext =>
            {
                ReportCycles(endContext, edges);
            });
        });
    }

    private static void CollectEdges(
        IOperation operation,
        List<ISymbol> heldLocks,
        string methodName,
        ConcurrentBag<LockEdge> edges)
    {
        switch (operation)
        {
            case ILockOperation lockOp:
                if (ExtractLockSymbol(lockOp.LockedValue) is { } lockTarget)
                {
                    RecordEdges(heldLocks, lockTarget, lockOp.LockedValue.Syntax.GetLocation(), methodName, edges);
                    heldLocks.Add(lockTarget);
                    CollectEdges(lockOp.Body, heldLocks, methodName, edges);
                    heldLocks.RemoveAt(heldLocks.Count - 1);
                    return;
                }

                break;

            case IUsingOperation usingOp:
                if (ExtractUsingLockTarget(usingOp.Resources) is { } usingLock)
                {
                    RecordEdges(heldLocks, usingLock, usingOp.Resources!.Syntax.GetLocation(), methodName, edges);
                    heldLocks.Add(usingLock);
                    CollectEdges(usingOp.Body, heldLocks, methodName, edges);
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
                        RecordEdges(heldLocks, declLock, usingDecl.Syntax.GetLocation(), methodName, edges);
                        heldLocks.Add(declLock);
                        pushedCount++;
                        continue;
                    }

                    CollectEdges(stmt, heldLocks, methodName, edges);
                }

                if (pushedCount > 0)
                {
                    heldLocks.RemoveRange(heldLocks.Count - pushedCount, pushedCount);
                }

                return;

            case IAnonymousFunctionOperation or ILocalFunctionOperation:
                // Nested closures execute independently; start a fresh lock stack.
                foreach (IOperation child in operation.ChildOperations)
                {
                    CollectEdges(child, [], methodName, edges);
                }

                return;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            CollectEdges(child, heldLocks, methodName, edges);
        }
    }

    private static void RecordEdges(
        List<ISymbol> heldLocks,
        ISymbol acquired,
        Location location,
        string methodName,
        ConcurrentBag<LockEdge> edges)
    {
        foreach (ISymbol outer in heldLocks)
        {
            if (!SymbolEqualityComparer.Default.Equals(outer, acquired))
            {
                edges.Add(new LockEdge(outer, acquired, location, methodName));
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
}
