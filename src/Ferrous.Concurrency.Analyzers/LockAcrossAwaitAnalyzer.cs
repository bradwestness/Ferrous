using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// CFG-based Roslyn analyzer (<c>FE0502</c>) flagging synchronous locks (<c>Monitor</c>,
/// <c>ReaderWriterLockSlim</c>, <c>SpinLock</c>, <c>Mutex</c>, <c>Lock</c>, or lease wrappers
/// releasing one) held across <c>await</c> points (<c>clippy::await_holding_lock</c>).
/// Async-safe gates such as <c>SemaphoreSlim</c> and <c>AsyncMutex&lt;T&gt;</c> are intentionally allowed.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LockAcrossAwaitAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for holding a lock across an <c>await</c> expression.</summary>
    public const string LockHeldAcrossAwaitDiagnosticId = FerrousDiagnostics.LockHeldAcrossAwait;

    private const string HelpUri = "https://github.com/bradwestness/Ferrous/wiki/Concurrency-Analyzers";

    /// <summary>FE0502: Lock held across an await point.</summary>
    public static readonly DiagnosticDescriptor LockHeldAcrossAwaitRule = new(
        id: LockHeldAcrossAwaitDiagnosticId,
        title: "Lock held across await point",
        messageFormat: "lock '{0}' is held across an 'await' point (acquired at line {1}); help: release the lock before awaiting or use 'AsyncMutex<T>' for async-safe critical sections",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri,
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(LockHeldAcrossAwaitRule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            var effectMap = new ConcurrentDictionary<IMethodSymbol, MethodLockEffect>(SymbolEqualityComparer.Default);
            var asyncBlocks = new ConcurrentBag<(IMethodSymbol Method, ControlFlowGraph Cfg)>();

            compilationContext.RegisterOperationBlockAction(blockContext =>
            {
                if (blockContext.OwningSymbol is not IMethodSymbol method)
                {
                    return;
                }

                IMethodSymbol origMethod = method.OriginalDefinition;
                foreach (IOperation root in blockContext.OperationBlocks)
                {
                    MethodLockEffect effect = ComputeMethodLockEffect(root);
                    if (!effect.IsEmpty)
                    {
                        effectMap[origMethod] = effect;
                    }

                    if (!method.IsAsync)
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
                        IMethodBodyOperation methodBody => ControlFlowGraph.Create(methodBody, blockContext.CancellationToken),
                        IBlockOperation blockOp => ControlFlowGraph.Create(blockOp, blockContext.CancellationToken),
                        _ => null,
                    };

                    if (cfg is not null)
                    {
                        asyncBlocks.Add((origMethod, cfg));
                    }
                }
            });

            compilationContext.RegisterCompilationEndAction(endContext =>
            {
                foreach ((IMethodSymbol method, ControlFlowGraph cfg) in asyncBlocks)
                {
                    AnalyzeCfg(cfg, method, endContext, effectMap);
                }
            });
        });
    }

    private static void AnalyzeCfg(
        ControlFlowGraph cfg,
        IMethodSymbol owningMethod,
        CompilationAnalysisContext context,
        ConcurrentDictionary<IMethodSymbol, MethodLockEffect> effectMap)
    {
        int blockCount = cfg.Blocks.Length;
        var inStates = new Dictionary<ISymbol, Location>[blockCount];
        var outStates = new Dictionary<ISymbol, Location>[blockCount];
        var leaseLocks = new Dictionary<ISymbol, ImmutableArray<ISymbol>>(SymbolEqualityComparer.Default);
        var leaseCaptures = new Dictionary<CaptureId, ImmutableArray<ISymbol>>();
        var predecessors = new List<(int PredOrdinal, ImmutableArray<ControlFlowRegion> FinallyRegions)>[blockCount];

        for (int i = 0; i < blockCount; i++)
        {
            inStates[i] = new Dictionary<ISymbol, Location>(SymbolEqualityComparer.Default);
            outStates[i] = new Dictionary<ISymbol, Location>(SymbolEqualityComparer.Default);
            predecessors[i] = [];
        }

        for (int i = 0; i < blockCount; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            if (block.FallThroughSuccessor is { Destination: { } fall } fallBranch)
            {
                predecessors[fall.Ordinal].Add((i, fallBranch.FinallyRegions));
            }

            if (block.ConditionalSuccessor is { Destination: { } cond } condBranch)
            {
                predecessors[cond.Ordinal].Add((i, condBranch.FinallyRegions));
            }
        }

        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 0; i < blockCount; i++)
            {
                BasicBlock block = cfg.Blocks[i];
                var state = new Dictionary<ISymbol, Location>(SymbolEqualityComparer.Default);
                foreach ((int pred, ImmutableArray<ControlFlowRegion> finallyRegions) in predecessors[i])
                {
                    Dictionary<ISymbol, Location> edgeState = outStates[pred];
                    if (!finallyRegions.IsEmpty && edgeState.Count > 0)
                    {
                        edgeState = ApplyFinallyRegions(cfg, finallyRegions, edgeState, leaseLocks, leaseCaptures, owningMethod, context, effectMap);
                    }

                    foreach (KeyValuePair<ISymbol, Location> kv in edgeState)
                    {
                        if (!state.ContainsKey(kv.Key))
                        {
                            state[kv.Key] = kv.Value;
                        }
                    }
                }

                inStates[i] = new Dictionary<ISymbol, Location>(state, SymbolEqualityComparer.Default);

                foreach (IOperation op in block.Operations)
                {
                    ProcessOperation(op, state, leaseLocks, leaseCaptures, report: false, owningMethod, context, reported: null, effectMap);
                }

                if (block.BranchValue is not null)
                {
                    ProcessOperation(block.BranchValue, state, leaseLocks, leaseCaptures, report: false, owningMethod, context, reported: null, effectMap);
                }

                if (!DictionaryKeysEqual(state, outStates[i]))
                {
                    outStates[i] = state;
                    changed = true;
                }
            }
        }

        var reported = new HashSet<(Location AwaitLoc, ISymbol LockSym)>();
        for (int i = 0; i < blockCount; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            var state = new Dictionary<ISymbol, Location>(inStates[i], SymbolEqualityComparer.Default);
            foreach (IOperation op in block.Operations)
            {
                ProcessOperation(op, state, leaseLocks, leaseCaptures, report: true, owningMethod, context, reported, effectMap);
            }

            if (block.BranchValue is not null)
            {
                ProcessOperation(block.BranchValue, state, leaseLocks, leaseCaptures, report: true, owningMethod, context, reported, effectMap);
            }
        }
    }

    private static Dictionary<ISymbol, Location> ApplyFinallyRegions(
        ControlFlowGraph cfg,
        ImmutableArray<ControlFlowRegion> finallyRegions,
        Dictionary<ISymbol, Location> sourceState,
        Dictionary<ISymbol, ImmutableArray<ISymbol>> leaseLocks,
        Dictionary<CaptureId, ImmutableArray<ISymbol>> leaseCaptures,
        IMethodSymbol owningMethod,
        CompilationAnalysisContext context,
        ConcurrentDictionary<IMethodSymbol, MethodLockEffect> effectMap)
    {
        var edgeState = new Dictionary<ISymbol, Location>(sourceState, SymbolEqualityComparer.Default);
        foreach (ControlFlowRegion region in finallyRegions)
        {
            for (int ordinal = region.FirstBlockOrdinal; ordinal <= region.LastBlockOrdinal; ordinal++)
            {
                BasicBlock finallyBlock = cfg.Blocks[ordinal];
                foreach (IOperation op in finallyBlock.Operations)
                {
                    ProcessOperation(op, edgeState, leaseLocks, leaseCaptures, report: false, owningMethod, context, reported: null, effectMap);
                }

                if (finallyBlock.BranchValue is not null)
                {
                    ProcessOperation(finallyBlock.BranchValue, edgeState, leaseLocks, leaseCaptures, report: false, owningMethod, context, reported: null, effectMap);
                }
            }
        }

        return edgeState;
    }

    private static void ProcessOperation(
        IOperation operation,
        Dictionary<ISymbol, Location> heldLocks,
        Dictionary<ISymbol, ImmutableArray<ISymbol>> leaseLocks,
        Dictionary<CaptureId, ImmutableArray<ISymbol>> leaseCaptures,
        bool report,
        IMethodSymbol owningMethod,
        CompilationAnalysisContext context,
        HashSet<(Location, ISymbol)>? reported,
        ConcurrentDictionary<IMethodSymbol, MethodLockEffect> effectMap)
    {
        if (operation is ISimpleAssignmentOperation assign
            && ExtractSymbol(assign.Target) is { } assignedSym)
        {
            ImmutableArray<ISymbol> acquiredByRhs = ProcessRhsAndCollectAcquired(
                assign.Value,
                heldLocks,
                leaseLocks,
                leaseCaptures,
                report,
                owningMethod,
                context,
                reported,
                effectMap);
            if (!acquiredByRhs.IsEmpty)
            {
                leaseLocks[assignedSym] = acquiredByRhs;
            }

            return;
        }

        if (operation is IFlowCaptureOperation capture)
        {
            ImmutableArray<ISymbol> acquiredByRhs = ProcessRhsAndCollectAcquired(
                capture.Value,
                heldLocks,
                leaseLocks,
                leaseCaptures,
                report,
                owningMethod,
                context,
                reported,
                effectMap);
            if (!acquiredByRhs.IsEmpty)
            {
                leaseCaptures[capture.Id] = acquiredByRhs;
            }

            return;
        }

        if (operation is IAwaitOperation awaitOp)
        {
            // If awaiting a lock acquire itself, report any OTHER held locks before acquiring this one.
            ISymbol? acquiringSym = TryGetAcquireSymbol(awaitOp.Operation);

            if (report && heldLocks.Count > 0)
            {
                Location awaitLoc = awaitOp.Syntax.GetLocation();
                foreach (KeyValuePair<ISymbol, Location> kv in heldLocks)
                {
                    if (acquiringSym is not null && SymbolEqualityComparer.Default.Equals(kv.Key, acquiringSym))
                    {
                        continue;
                    }

                    if (reported is null || reported.Add((awaitLoc, kv.Key)))
                    {
                        int line = kv.Value.GetLineSpan().StartLinePosition.Line + 1;
                        context.ReportDiagnostic(Diagnostic.Create(
                            LockHeldAcrossAwaitRule,
                            awaitLoc,
                            additionalLocations: [kv.Value],
                            kv.Key.Name,
                            line));
                    }
                }
            }

            if (acquiringSym is not null)
            {
                heldLocks[acquiringSym] = awaitOp.Syntax.GetLocation();
            }
            else if (Unwrap(awaitOp.Operation) is IInvocationOperation awaitedInv)
            {
                ApplyHelperEffect(awaitedInv, heldLocks, owningMethod, effectMap);
            }

            return;
        }

        if (operation is IInvocationOperation inv)
        {
            if (TryGetAcquireSymbol(inv) is { } acq)
            {
                heldLocks[acq] = inv.Syntax.GetLocation();
                return;
            }

            if (TryGetReleaseSymbol(inv) is { } rel)
            {
                heldLocks.Remove(rel);
                return;
            }

            if (inv.TargetMethod.Name is "Dispose" or "DisposeAsync"
                && inv.Instance is not null
                && TryReleaseLeasedLocks(inv.Instance, heldLocks, leaseLocks, leaseCaptures))
            {
                return;
            }

            ApplyHelperEffect(inv, heldLocks, owningMethod, effectMap);
        }
        else if (operation is IObjectCreationOperation { Constructor: { } ctor } objCreate)
        {
            ApplyMethodEffect(ctor.OriginalDefinition, objCreate.Syntax.GetLocation(), heldLocks, owningMethod, effectMap);
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            ProcessOperation(child, heldLocks, leaseLocks, leaseCaptures, report, owningMethod, context, reported, effectMap);
        }
    }

    private static bool TryReleaseLeasedLocks(
        IOperation instance,
        Dictionary<ISymbol, Location> heldLocks,
        Dictionary<ISymbol, ImmutableArray<ISymbol>> leaseLocks,
        Dictionary<CaptureId, ImmutableArray<ISymbol>> leaseCaptures)
    {
        IOperation unwrapped = Unwrap(instance);
        if (ExtractSymbol(unwrapped) is { } disposedSym
            && leaseLocks.TryGetValue(disposedSym, out ImmutableArray<ISymbol> leasedBySym))
        {
            foreach (ISymbol lockSym in leasedBySym)
            {
                heldLocks.Remove(lockSym);
            }

            return true;
        }

        if (unwrapped is IFlowCaptureReferenceOperation capRef
            && leaseCaptures.TryGetValue(capRef.Id, out ImmutableArray<ISymbol> leasedByCap))
        {
            foreach (ISymbol lockSym in leasedByCap)
            {
                heldLocks.Remove(lockSym);
            }

            return true;
        }

        return false;
    }

    private static ImmutableArray<ISymbol> ProcessRhsAndCollectAcquired(
        IOperation rhs,
        Dictionary<ISymbol, Location> heldLocks,
        Dictionary<ISymbol, ImmutableArray<ISymbol>> leaseLocks,
        Dictionary<CaptureId, ImmutableArray<ISymbol>> leaseCaptures,
        bool report,
        IMethodSymbol owningMethod,
        CompilationAnalysisContext context,
        HashSet<(Location, ISymbol)>? reported,
        ConcurrentDictionary<IMethodSymbol, MethodLockEffect> effectMap)
    {
        var before = new HashSet<ISymbol>(heldLocks.Keys, SymbolEqualityComparer.Default);
        ProcessOperation(rhs, heldLocks, leaseLocks, leaseCaptures, report, owningMethod, context, reported, effectMap);
        if (heldLocks.Count <= before.Count)
        {
            return [];
        }

        var added = ImmutableArray.CreateBuilder<ISymbol>();
        foreach (ISymbol key in heldLocks.Keys)
        {
            if (!before.Contains(key))
            {
                added.Add(key);
            }
        }

        return added.ToImmutable();
    }

    private static void ApplyHelperEffect(
        IInvocationOperation inv,
        Dictionary<ISymbol, Location> heldLocks,
        IMethodSymbol owningMethod,
        ConcurrentDictionary<IMethodSymbol, MethodLockEffect> effectMap)
    {
        IMethodSymbol callee = inv.TargetMethod.OriginalDefinition;
        if (callee.Name == "ConfigureAwait" && inv.Instance is not null && Unwrap(inv.Instance) is IInvocationOperation innerInv)
        {
            callee = innerInv.TargetMethod.OriginalDefinition;
        }

        ApplyMethodEffect(callee, inv.Syntax.GetLocation(), heldLocks, owningMethod, effectMap);
    }

    private static void ApplyMethodEffect(
        IMethodSymbol callee,
        Location callLocation,
        Dictionary<ISymbol, Location> heldLocks,
        IMethodSymbol owningMethod,
        ConcurrentDictionary<IMethodSymbol, MethodLockEffect> effectMap)
    {
        if (SymbolEqualityComparer.Default.Equals(callee, owningMethod)
            || !effectMap.TryGetValue(callee, out MethodLockEffect? effect))
        {
            return;
        }

        foreach (ISymbol rel in effect.Released)
        {
            heldLocks.Remove(rel);
        }

        foreach (ISymbol acq in effect.Acquired)
        {
            heldLocks[acq] = callLocation;
        }
    }

    private static MethodLockEffect ComputeMethodLockEffect(IOperation bodyOp)
    {
        var acquired = new List<ISymbol>();
        var released = new List<ISymbol>();
        foreach (IOperation op in bodyOp.DescendantsAndSelf())
        {
            if (op is IInvocationOperation inv)
            {
                if (TryGetAcquireSymbol(inv) is { } acq)
                {
                    if (!acquired.Contains(acq, SymbolEqualityComparer.Default))
                    {
                        acquired.Add(acq);
                    }
                }
                else if (TryGetReleaseSymbol(inv) is { } rel)
                {
                    int idx = acquired.FindIndex(s => SymbolEqualityComparer.Default.Equals(s, rel));
                    if (idx >= 0)
                    {
                        acquired.RemoveAt(idx);
                    }
                    else if (!released.Contains(rel, SymbolEqualityComparer.Default))
                    {
                        released.Add(rel);
                    }
                }
            }
        }

        return acquired.Count == 0 && released.Count == 0
            ? MethodLockEffect.Empty
            : new MethodLockEffect(acquired.ToImmutableArray(), released.ToImmutableArray());
    }

    private sealed class MethodLockEffect(ImmutableArray<ISymbol> acquired, ImmutableArray<ISymbol> released)
    {
        public static readonly MethodLockEffect Empty = new([], []);

        public ImmutableArray<ISymbol> Acquired { get; } = acquired;

        public ImmutableArray<ISymbol> Released { get; } = released;

        public bool IsEmpty => Acquired.IsEmpty && Released.IsEmpty;
    }

    private static ISymbol? TryGetAcquireSymbol(IOperation operation)
    {
        IOperation current = Unwrap(operation);
        if (current is not IInvocationOperation inv)
        {
            return null;
        }

        // Handle ConfigureAwait(false) wrapping WaitAsync()
        if (inv.TargetMethod.Name == "ConfigureAwait" && inv.Instance is not null)
        {
            return TryGetAcquireSymbol(inv.Instance);
        }

        string? typeName = inv.TargetMethod.ContainingType?.ToDisplayString();
        string methodName = inv.TargetMethod.Name;

        if (typeName == "System.Threading.ReaderWriterLockSlim"
            && methodName is "EnterReadLock" or "EnterWriteLock" or "EnterUpgradeableReadLock"
            && inv.Instance is not null)
        {
            return ExtractSymbol(inv.Instance);
        }

        if (typeName == "System.Threading.Monitor" && methodName == "Enter" && inv.Arguments.Length >= 1)
        {
            return ExtractSymbol(inv.Arguments[0].Value);
        }

        if (typeName == "System.Threading.SpinLock" && methodName == "Enter" && inv.Instance is not null)
        {
            return ExtractSymbol(inv.Instance);
        }

        if (methodName == "WaitOne"
            && inv.Instance is not null
            && inv.Instance.Type?.ToDisplayString() == "System.Threading.Mutex")
        {
            return ExtractSymbol(inv.Instance);
        }

        if (typeName == "System.Threading.Lock" && methodName == "Enter" && inv.Instance is not null)
        {
            return ExtractSymbol(inv.Instance);
        }

        return null;
    }

    private static ISymbol? TryGetReleaseSymbol(IInvocationOperation inv)
    {
        string? typeName = inv.TargetMethod.ContainingType?.ToDisplayString();
        string methodName = inv.TargetMethod.Name;

        if (typeName == "System.Threading.ReaderWriterLockSlim"
            && methodName is "ExitReadLock" or "ExitWriteLock" or "ExitUpgradeableReadLock"
            && inv.Instance is not null)
        {
            return ExtractSymbol(inv.Instance);
        }

        if (typeName == "System.Threading.Monitor" && methodName == "Exit" && inv.Arguments.Length >= 1)
        {
            return ExtractSymbol(inv.Arguments[0].Value);
        }

        if (typeName == "System.Threading.SpinLock" && methodName == "Exit" && inv.Instance is not null)
        {
            return ExtractSymbol(inv.Instance);
        }

        if (typeName == "System.Threading.Mutex" && methodName == "ReleaseMutex" && inv.Instance is not null)
        {
            return ExtractSymbol(inv.Instance);
        }

        if (typeName == "System.Threading.Lock" && methodName == "Exit" && inv.Instance is not null)
        {
            return ExtractSymbol(inv.Instance);
        }

        return null;
    }

    private static ISymbol? ExtractSymbol(IOperation operation)
    {
        return Unwrap(operation) switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation param => param.Parameter,
            IFieldReferenceOperation field => field.Field,
            _ => null,
        };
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

    private static bool DictionaryKeysEqual(
        Dictionary<ISymbol, Location> a,
        Dictionary<ISymbol, Location> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (ISymbol key in a.Keys)
        {
            if (!b.ContainsKey(key))
            {
                return false;
            }
        }

        return true;
    }
}
