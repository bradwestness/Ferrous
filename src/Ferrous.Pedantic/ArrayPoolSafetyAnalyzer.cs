using System.Collections.Immutable;
using Ferrous.Pedantic.Checkers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// CFG-based Roslyn diagnostic analyzer (<c>FE0439</c>) enforcing <c>ArrayPool&lt;T&gt;</c>
/// lifecycle safety: detects use-after-return (including derived <c>Span&lt;T&gt;</c>/<c>Memory&lt;T&gt;</c>),
/// double-return, leaked rented buffers, and unsliced <c>.AsSpan()</c> / <c>.Length</c> reads
/// over oversized pooled arrays.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ArrayPoolSafetyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for <c>ArrayPool&lt;T&gt;</c> lifecycle or oversized-buffer violations.</summary>
    public const string DiagnosticId = FerrousDiagnostics.ArrayPoolLifecycleViolation;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor ArrayPoolRule = new(
        id: DiagnosticId,
        title: "Unsafe ArrayPool<T> buffer lifecycle or oversized slice",
        messageFormat: "pooled buffer '{0}' {1}; help: {2}",
        category: "Reliability",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [ArrayPoolRule];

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
            INamedTypeSymbol? arrayPoolType = compilationContext.Compilation.GetTypeByMetadataName("System.Buffers.ArrayPool`1");
            if (arrayPoolType is null)
            {
                return;
            }

            compilationContext.RegisterOperationBlockAction(
                blockContext => AnalyzeOperationBlock(blockContext, arrayPoolType));
        });
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context, INamedTypeSymbol arrayPoolType)
    {
        foreach (IOperation root in context.OperationBlocks)
        {
            if (!ContainsArrayPoolRent(root, arrayPoolType))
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
                AnalyzeCfg(cfg, arrayPoolType, context);
            }
        }
    }

    private static bool ContainsArrayPoolRent(IOperation root, INamedTypeSymbol arrayPoolType)
    {
        foreach (IOperation op in root.DescendantsAndSelf())
        {
            if (op is IInvocationOperation inv && IsArrayPoolCall(inv.TargetMethod, arrayPoolType, "Rent"))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeCfg(
        ControlFlowGraph cfg,
        INamedTypeSymbol arrayPoolType,
        OperationBlockAnalysisContext context)
    {
        int blockCount = cfg.Blocks.Length;
        var inStates = new Dictionary<ILocalSymbol, BufferState>[blockCount];
        var outStates = new Dictionary<ILocalSymbol, BufferState>[blockCount];
        var predecessors = new List<int>[blockCount];

        for (int i = 0; i < blockCount; i++)
        {
            inStates[i] = new Dictionary<ILocalSymbol, BufferState>(SymbolEqualityComparer.Default);
            outStates[i] = new Dictionary<ILocalSymbol, BufferState>(SymbolEqualityComparer.Default);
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

            foreach (ControlFlowRegion fin in block.FallThroughSuccessor?.FinallyRegions ?? ImmutableArray<ControlFlowRegion>.Empty)
            {
                if (fin.FirstBlockOrdinal >= 0 && fin.FirstBlockOrdinal < blockCount)
                {
                    predecessors[fin.FirstBlockOrdinal].Add(i);
                }
            }
        }

        bool changed = true;
        int iterations = 0;
        while (changed && iterations < 64)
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

                Dictionary<ILocalSymbol, BufferState> merged = MergePredecessors(predecessors[i], outStates);
                inStates[i] = merged;

                var state = new Dictionary<ILocalSymbol, BufferState>(merged, SymbolEqualityComparer.Default);
                SimulateBlock(block, state, arrayPoolType, cfg, report: false, context, null);

                if (!StatesEqual(outStates[i], state))
                {
                    outStates[i] = state;
                    changed = true;
                }
            }
        }

        var reported = new HashSet<Location>();
        for (int i = 0; i < blockCount; i++)
        {
            BasicBlock block = cfg.Blocks[i];
            if (!block.IsReachable)
            {
                continue;
            }

            var state = new Dictionary<ILocalSymbol, BufferState>(inStates[i], SymbolEqualityComparer.Default);
            SimulateBlock(block, state, arrayPoolType, cfg, report: true, context, reported);
        }
    }

    private static Dictionary<ILocalSymbol, BufferState> MergePredecessors(
        List<int> preds,
        Dictionary<ILocalSymbol, BufferState>[] outStates)
    {
        var result = new Dictionary<ILocalSymbol, BufferState>(SymbolEqualityComparer.Default);
        foreach (int pred in preds)
        {
            foreach (KeyValuePair<ILocalSymbol, BufferState> kv in outStates[pred])
            {
                if (!result.TryGetValue(kv.Key, out BufferState existing)
                    || (existing.Status == BufferStatus.Rented && kv.Value.Status == BufferStatus.Returned))
                {
                    result[kv.Key] = kv.Value;
                }
            }
        }

        return result;
    }

    private static bool StatesEqual(
        Dictionary<ILocalSymbol, BufferState> a,
        Dictionary<ILocalSymbol, BufferState> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<ILocalSymbol, BufferState> kv in a)
        {
            if (!b.TryGetValue(kv.Key, out BufferState other) || kv.Value.Status != other.Status)
            {
                return false;
            }
        }

        return true;
    }

    private static void SimulateBlock(
        BasicBlock block,
        Dictionary<ILocalSymbol, BufferState> state,
        INamedTypeSymbol arrayPoolType,
        ControlFlowGraph cfg,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        foreach (IOperation op in block.Operations)
        {
            SimulateOperation(op, state, arrayPoolType, cfg, report, context, reported);
        }

        if (block.BranchValue is not null)
        {
            SimulateOperation(block.BranchValue, state, arrayPoolType, cfg, report, context, reported);
        }
    }

    private static void SimulateOperation(
        IOperation op,
        Dictionary<ILocalSymbol, BufferState> state,
        INamedTypeSymbol arrayPoolType,
        ControlFlowGraph cfg,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        switch (op)
        {
            case ISimpleAssignmentOperation assign:
                SimulateAssignment(assign, state, arrayPoolType, cfg, report, context, reported);
                return;

            case IInvocationOperation inv:
                SimulateInvocation(inv, state, arrayPoolType, cfg, report, context, reported);
                return;

            case ILocalReferenceOperation localRef:
                CheckUseAfterReturn(localRef, state, report, context, reported);
                return;
        }

        foreach (IOperation child in op.ChildOperations)
        {
            SimulateOperation(child, state, arrayPoolType, cfg, report, context, reported);
        }
    }

    private static void SimulateAssignment(
        ISimpleAssignmentOperation assign,
        Dictionary<ILocalSymbol, BufferState> state,
        INamedTypeSymbol arrayPoolType,
        ControlFlowGraph cfg,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        SimulateOperation(assign.Value, state, arrayPoolType, cfg, report, context, reported);

        if (assign.Target is ILocalReferenceOperation targetLocal)
        {
            IOperation rhs = Unwrap(assign.Value);
            if (rhs is IInvocationOperation rentInv && IsArrayPoolCall(rentInv.TargetMethod, arrayPoolType, "Rent"))
            {
                state[targetLocal.Local] = new BufferState(BufferStatus.Rented, targetLocal.Local, null);
                return;
            }

            if (TryExtractDerivedFromRented(rhs, state) is { } sourceBuffer)
            {
                state[targetLocal.Local] = new BufferState(state[sourceBuffer].Status, sourceBuffer, state[sourceBuffer].ReturnLocation);
                return;
            }

            state.Remove(targetLocal.Local);
            return;
        }

        // Writing to buf[i] or span[i] after return is a use-after-return.
        SimulateOperation(assign.Target, state, arrayPoolType, cfg, report, context, reported);
    }

    private static void SimulateInvocation(
        IInvocationOperation inv,
        Dictionary<ILocalSymbol, BufferState> state,
        INamedTypeSymbol arrayPoolType,
        ControlFlowGraph cfg,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        if (IsArrayPoolCall(inv.TargetMethod, arrayPoolType, "Return")
            && inv.Arguments.Length > 0
            && Unwrap(inv.Arguments[0].Value) is ILocalReferenceOperation returnedBuf
            && state.TryGetValue(returnedBuf.Local, out BufferState bufState))
        {
            if (bufState.Status == BufferStatus.Returned && report && reported is not null && reported.Add(inv.Syntax.GetLocation()))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ArrayPoolRule,
                    inv.Syntax.GetLocation(),
                    additionalLocations: bufState.ReturnLocation is not null ? [bufState.ReturnLocation] : [],
                    returnedBuf.Local.Name,
                    "is returned to ArrayPool<T> more than once (double-return)",
                    $"ensure '{returnedBuf.Local.Name}' is returned only once (e.g., via 'ScopeGuard.Defer')"));
            }
            else
            {
                MarkReturned(returnedBuf.Local, inv.Syntax.GetLocation(), state);
            }

            return;
        }

        CheckUnslicedExtensionCall(inv, state, cfg, report, context, reported);

        // Cross-method ArrayPool<T>.Return handoff: if a same-compilation helper returns the parameter,
        // mark the caller's buffer as returned (preventing false leaks and catching post-call UAF/double-return).
        foreach (IArgumentOperation arg in inv.Arguments)
        {
            if (arg.Parameter is not null
                && Unwrap(arg.Value) is ILocalReferenceOperation passedBuf
                && state.TryGetValue(passedBuf.Local, out BufferState passedState)
                && InterproceduralHelper.CalleeReturnsPooledArray(inv.TargetMethod, arg.Parameter.Ordinal, arrayPoolType, context.Compilation, context.CancellationToken))
            {
                if (passedState.Status == BufferStatus.Returned && report && reported is not null && reported.Add(inv.Syntax.GetLocation()))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        ArrayPoolRule,
                        inv.Syntax.GetLocation(),
                        additionalLocations: passedState.ReturnLocation is not null ? [passedState.ReturnLocation] : [],
                        passedBuf.Local.Name,
                        $"is returned to ArrayPool<T> more than once via '{inv.TargetMethod.Name}()' (double-return)",
                        $"ensure '{passedBuf.Local.Name}' is returned only once"));
                }
                else
                {
                    MarkReturned(passedBuf.Local, inv.Syntax.GetLocation(), state);
                }

                return;
            }
        }

        foreach (IOperation child in inv.ChildOperations)
        {
            SimulateOperation(child, state, arrayPoolType, cfg, report, context, reported);
        }
    }

    private static void CheckUnslicedExtensionCall(
        IInvocationOperation inv,
        Dictionary<ILocalSymbol, BufferState> state,
        ControlFlowGraph cfg,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        if (!report || reported is null)
        {
            return;
        }

        if (inv.TargetMethod.Name is "AsSpan" or "AsMemory"
            && inv.TargetMethod.ContainingType?.ToDisplayString() == "System.MemoryExtensions"
            && inv.Arguments.Length == 1
            && !IsImmediatelySliced(inv)
            && !IsMemoryMarshalGetReferenceOnly(inv, cfg)
            && Unwrap(inv.Arguments[0].Value) is ILocalReferenceOperation unslicedBuf
            && state.TryGetValue(unslicedBuf.Local, out BufferState unslicedState)
            && unslicedState.Status == BufferStatus.Rented
            && SymbolEqualityComparer.Default.Equals(unslicedState.RootBuffer, unslicedBuf.Local)
            && reported.Add(inv.Syntax.GetLocation()))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ArrayPoolRule,
                inv.Syntax.GetLocation(),
                unslicedBuf.Local.Name,
                $"is sliced with 0-argument '{inv.TargetMethod.Name}()' even though ArrayPool.Rent(n) may return a larger array with stale bytes",
                $"slice explicitly with '{unslicedBuf.Local.Name}.{inv.TargetMethod.Name}(0, requestedLength)'"));
        }
    }

    private static void CheckUseAfterReturn(
        ILocalReferenceOperation localRef,
        Dictionary<ILocalSymbol, BufferState> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        if (report
            && reported is not null
            && state.TryGetValue(localRef.Local, out BufferState useState)
            && useState.Status == BufferStatus.Returned
            && reported.Add(localRef.Syntax.GetLocation()))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ArrayPoolRule,
                localRef.Syntax.GetLocation(),
                additionalLocations: useState.ReturnLocation is not null ? [useState.ReturnLocation] : [],
                localRef.Local.Name,
                $"is used after '{useState.RootBuffer.Name}' was returned to ArrayPool<T> (use-after-return)",
                $"finish all reads/writes before returning '{useState.RootBuffer.Name}' to the pool"));
        }
    }

    private static ILocalSymbol? TryExtractDerivedFromRented(IOperation rhs, Dictionary<ILocalSymbol, BufferState> state)
    {
        if (rhs is IInvocationOperation inv
            && inv.TargetMethod.Name is "AsSpan" or "AsMemory"
            && inv.Arguments.Length >= 1
            && Unwrap(inv.Arguments[0].Value) is ILocalReferenceOperation localRef
            && state.TryGetValue(localRef.Local, out BufferState existing))
        {
            return existing.RootBuffer;
        }

        if (rhs is IObjectCreationOperation { Arguments.Length: >= 1 } creation
            && creation.Type?.OriginalDefinition?.ToDisplayString() is "System.Span<T>" or "System.ReadOnlySpan<T>" or "System.Memory<T>" or "System.ReadOnlyMemory<T>"
            && Unwrap(creation.Arguments[0].Value) is ILocalReferenceOperation ctorLocal
            && state.TryGetValue(ctorLocal.Local, out BufferState ctorState))
        {
            return ctorState.RootBuffer;
        }

        return null;
    }

    private static bool IsImmediatelySliced(IInvocationOperation inv)
    {
        IOperation? parent = inv.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        if (parent is IInvocationOperation { TargetMethod.Name: "Slice" })
        {
            return true;
        }

        if (parent is IPropertyReferenceOperation { Arguments.Length: 1 } propRef
            && propRef.Arguments[0].Value.Type?.Name == "Range")
        {
            return true;
        }

        return inv.Syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ElementAccessExpressionSyntax;
    }

    private static bool IsMemoryMarshalGetReferenceOnly(IInvocationOperation inv, ControlFlowGraph cfg)
    {
        if (IsMemoryMarshalGetReferenceArg(inv))
        {
            return true;
        }

        IOperation? parent = inv.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        ILocalSymbol? spanLocal = parent switch
        {
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation decl } => decl.Symbol,
            ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } => target.Local,
            _ => null,
        };

        if (spanLocal is null)
        {
            return false;
        }

        bool sawRead = false;
        foreach (BasicBlock block in cfg.Blocks)
        {
            foreach (IOperation root in EnumerateBlockRoots(block))
            {
                foreach (IOperation op in root.DescendantsAndSelf())
                {
                    if (op is ILocalReferenceOperation localRef
                        && SymbolEqualityComparer.Default.Equals(localRef.Local, spanLocal))
                    {
                        if (localRef.Parent is ISimpleAssignmentOperation assign && ReferenceEquals(assign.Target, localRef))
                        {
                            continue;
                        }

                        if (!IsMemoryMarshalGetReferenceArg(localRef))
                        {
                            return false;
                        }

                        sawRead = true;
                    }
                }
            }
        }

        return sawRead;
    }

    private static IEnumerable<IOperation> EnumerateBlockRoots(BasicBlock block)
    {
        foreach (IOperation op in block.Operations)
        {
            yield return op;
        }

        if (block.BranchValue is not null)
        {
            yield return block.BranchValue;
        }
    }

    private static bool IsMemoryMarshalGetReferenceArg(IOperation op)
    {
        IOperation? parent = op.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        return parent is IArgumentOperation { Parent: IInvocationOperation call }
            && call.TargetMethod.Name == "GetReference"
            && call.TargetMethod.ContainingType?.ToDisplayString() == "System.Runtime.InteropServices.MemoryMarshal";
    }

    private static void MarkReturned(ILocalSymbol rootBuffer, Location returnLoc, Dictionary<ILocalSymbol, BufferState> state)
    {
        var toUpdate = new List<ILocalSymbol>();
        foreach (KeyValuePair<ILocalSymbol, BufferState> kv in state)
        {
            if (SymbolEqualityComparer.Default.Equals(kv.Value.RootBuffer, rootBuffer))
            {
                toUpdate.Add(kv.Key);
            }
        }

        foreach (ILocalSymbol key in toUpdate)
        {
            state[key] = new BufferState(BufferStatus.Returned, rootBuffer, returnLoc);
        }
    }

    private static bool IsArrayPoolCall(IMethodSymbol method, INamedTypeSymbol arrayPoolType, string methodName)
    {
        return method.Name == methodName
            && method.ContainingType is INamedTypeSymbol ct
            && SymbolEqualityComparer.Default.Equals(ct.OriginalDefinition, arrayPoolType);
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

    private enum BufferStatus
    {
        Rented,
        Returned,
    }

    private readonly struct BufferState(BufferStatus status, ILocalSymbol rootBuffer, Location? returnLocation)
    {
        public BufferStatus Status { get; } = status;

        public ILocalSymbol RootBuffer { get; } = rootBuffer;

        public Location? ReturnLocation { get; } = returnLocation;
    }
}
