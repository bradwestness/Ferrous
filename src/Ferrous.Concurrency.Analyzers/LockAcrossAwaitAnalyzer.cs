using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// CFG-based Roslyn analyzer (<c>FE0502</c>) flagging <c>SemaphoreSlim</c>, <c>ReaderWriterLockSlim</c>,
/// or <c>Monitor</c> locks held across <c>await</c> points (<c>clippy::await_holding_lock</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LockAcrossAwaitAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for holding a lock across an <c>await</c> expression.</summary>
    public const string LockHeldAcrossAwaitDiagnosticId = "FE0502";

    private const string HelpUri = "https://github.com/bradwestness/Ferrous/wiki/Concurrency-Analyzers";

    /// <summary>FE0502: Lock held across an await point.</summary>
    public static readonly DiagnosticDescriptor LockHeldAcrossAwaitRule = new(
        id: LockHeldAcrossAwaitDiagnosticId,
        title: "Lock held across await point",
        messageFormat: "lock '{0}' is held across an 'await' point (acquired at line {1}); help: release the lock before awaiting or use 'AsyncMutex<T>' for async-safe critical sections",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(LockHeldAcrossAwaitRule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterOperationBlockAction(AnalyzeOperationBlock);
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context)
    {
        if (context.OwningSymbol is not IMethodSymbol { IsAsync: true })
        {
            return;
        }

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
                IBlockOperation blockOp => ControlFlowGraph.Create(blockOp, context.CancellationToken),
                _ => null,
            };

            if (cfg is null)
            {
                continue;
            }

            AnalyzeCfg(cfg, context);
        }
    }

    private static void AnalyzeCfg(ControlFlowGraph cfg, OperationBlockAnalysisContext context)
    {
        int blockCount = cfg.Blocks.Length;
        var inStates = new Dictionary<ISymbol, Location>[blockCount];
        var outStates = new Dictionary<ISymbol, Location>[blockCount];
        var predecessors = new List<int>[blockCount];

        for (int i = 0; i < blockCount; i++)
        {
            inStates[i] = new Dictionary<ISymbol, Location>(SymbolEqualityComparer.Default);
            outStates[i] = new Dictionary<ISymbol, Location>(SymbolEqualityComparer.Default);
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
                var state = new Dictionary<ISymbol, Location>(SymbolEqualityComparer.Default);
                foreach (int pred in predecessors[i])
                {
                    foreach (KeyValuePair<ISymbol, Location> kv in outStates[pred])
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
                    ProcessOperation(op, state, report: false, context, reported: null);
                }

                if (block.BranchValue is not null)
                {
                    ProcessOperation(block.BranchValue, state, report: false, context, reported: null);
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
                ProcessOperation(op, state, report: true, context, reported);
            }

            if (block.BranchValue is not null)
            {
                ProcessOperation(block.BranchValue, state, report: true, context, reported);
            }
        }
    }

    private static void ProcessOperation(
        IOperation operation,
        Dictionary<ISymbol, Location> heldLocks,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<(Location, ISymbol)>? reported)
    {
        if (operation is IAwaitOperation awaitOp)
        {
            // If awaiting WaitAsync() itself, report any OTHER held locks before acquiring this one.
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
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            ProcessOperation(child, heldLocks, report, context, reported);
        }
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

        if (typeName == "System.Threading.SemaphoreSlim" && methodName is "Wait" or "WaitAsync" && inv.Instance is not null)
        {
            return ExtractSymbol(inv.Instance);
        }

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

        return null;
    }

    private static ISymbol? TryGetReleaseSymbol(IInvocationOperation inv)
    {
        string? typeName = inv.TargetMethod.ContainingType?.ToDisplayString();
        string methodName = inv.TargetMethod.Name;

        if (typeName == "System.Threading.SemaphoreSlim" && methodName == "Release" && inv.Instance is not null)
        {
            return ExtractSymbol(inv.Instance);
        }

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
