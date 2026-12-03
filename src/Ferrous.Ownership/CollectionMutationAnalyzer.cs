using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0204</c>) enforcing Rust <c>E0502</c>-style aliasing safety
/// for collections: flags mutating a collection while a <c>CollectionsMarshal.AsSpan</c> /
/// <c>GetValueRefOrNullRef</c> borrow or a <c>foreach</c> enumerator is still live.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CollectionMutationAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for mutating a collection while a span, ref, or enumerator borrow is live.</summary>
    public const string DiagnosticId = FerrousDiagnostics.CollectionMutatedWhileBorrowed;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Ownership-Analyzer";

    private static readonly DiagnosticDescriptor CollectionMutationRule = new(
        id: DiagnosticId,
        title: "Cannot mutate collection while borrowed",
        messageFormat: "cannot mutate collection '{0}' via '{1}' while {2} '{3}' is still live; help: finish reading '{3}' before mutating '{0}', or iterate over a snapshot",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Mutating a collection while a CollectionsMarshal span/ref or foreach enumerator is live invalidates the borrow or throws at runtime.",
        helpLinkUri: HelpLinkUri);

    private static readonly HashSet<string> MutatingMethods =
    [
        "Add", "AddRange", "Remove", "RemoveAt", "RemoveAll", "Clear", "Insert", "InsertRange",
        "EnsureCapacity", "TrimExcess", "TryAdd", "SetCount", "Push", "Pop", "Enqueue", "Dequeue",
        "AddFirst", "AddLast", "RemoveFirst", "RemoveLast",
    ];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CollectionMutationRule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterOperationAction(AnalyzeForEachLoop, OperationKind.Loop);
        context.RegisterOperationBlockAction(AnalyzeOperationBlock);
    }

    private static void AnalyzeForEachLoop(OperationAnalysisContext context)
    {
        if (context.Operation is not IForEachLoopOperation forEach)
        {
            return;
        }

        ISymbol? collectionSymbol = ExtractCollectionSymbol(forEach.Collection);
        if (collectionSymbol is null)
        {
            return;
        }

        WalkForEachBody(forEach.Body, collectionSymbol, forEach.Collection, forEach.Syntax.GetLocation(), context);
    }

    private static void WalkForEachBody(
        IOperation operation,
        ISymbol collectionSymbol,
        IOperation collectionOp,
        Location loopLocation,
        OperationAnalysisContext context)
    {
        if (operation is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return;
        }

        if (TryGetCollectionMutation(operation, out ISymbol? target, out IOperation? targetOp, out string? mutationName)
            && SymbolEqualityComparer.Default.Equals(target, collectionSymbol)
            && HaveMatchingReceiver(collectionOp, targetOp)
            && !IsSafeForEachMutation(operation, collectionOp.Type)
            && !IsFollowedByExitStatement(operation))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                CollectionMutationRule,
                operation.Syntax.GetLocation(),
                additionalLocations: [loopLocation],
                collectionSymbol.Name,
                mutationName!,
                "foreach enumerator over",
                collectionSymbol.Name));
            return;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            WalkForEachBody(child, collectionSymbol, collectionOp, loopLocation, context);
        }
    }

    private static bool IsSafeForEachMutation(IOperation operation, ITypeSymbol? collectionType)
    {
        if (collectionType is not INamedTypeSymbol named)
        {
            return false;
        }

        string? ns = named.ContainingNamespace?.ToDisplayString();
        if (ns is "System.Collections.Concurrent" or "System.Collections.Immutable")
        {
            return true;
        }

        if (operation is IInvocationOperation { TargetMethod.Name: "Remove" }
            && ns == "System.Collections.Generic"
            && ((named.Name == "Dictionary" && named.Arity == 2)
                || (named.Name == "HashSet" && named.Arity == 1)))
        {
            return true;
        }

        return false;
    }

    private static bool IsFollowedByExitStatement(IOperation mutationOp)
    {
        IOperation? stmt = mutationOp;
        while (stmt is not null && stmt.Parent is not IBlockOperation)
        {
            stmt = stmt.Parent;
        }

        if (stmt?.Parent is not IBlockOperation block)
        {
            return false;
        }

        for (int i = 0; i < block.Operations.Length - 1; i++)
        {
            if (ReferenceEquals(block.Operations[i], stmt))
            {
                for (int j = i + 1; j < block.Operations.Length; j++)
                {
                    if (block.Operations[j] is IBranchOperation { BranchKind: BranchKind.Break }
                        or IReturnOperation
                        or IThrowOperation)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        return false;
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context)
    {
        foreach (IOperation root in context.OperationBlocks)
        {
            if (!ContainsCollectionsMarshalBorrow(root))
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
                AnalyzeCollectionsMarshalCfg(cfg, context);
            }
        }
    }

    private static bool ContainsCollectionsMarshalBorrow(IOperation root)
    {
        foreach (IOperation op in root.DescendantsAndSelf())
        {
            if (op is IInvocationOperation inv && TryGetMarshalBorrowKind(inv.TargetMethod, out _))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeCollectionsMarshalCfg(ControlFlowGraph cfg, OperationBlockAnalysisContext context)
    {
        int blockCount = cfg.Blocks.Length;
        var inStates = new Dictionary<ILocalSymbol, BorrowState>[blockCount];
        var outStates = new Dictionary<ILocalSymbol, BorrowState>[blockCount];
        var predecessors = new List<int>[blockCount];

        for (int i = 0; i < blockCount; i++)
        {
            inStates[i] = new Dictionary<ILocalSymbol, BorrowState>(SymbolEqualityComparer.Default);
            outStates[i] = new Dictionary<ILocalSymbol, BorrowState>(SymbolEqualityComparer.Default);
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

                var merged = MergePredecessors(predecessors[i], outStates);
                inStates[i] = merged;

                var state = new Dictionary<ILocalSymbol, BorrowState>(merged, SymbolEqualityComparer.Default);
                SimulateBlock(block, state, report: false, context, null);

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

            var state = new Dictionary<ILocalSymbol, BorrowState>(inStates[i], SymbolEqualityComparer.Default);
            SimulateBlock(block, state, report: true, context, reported);
        }
    }

    private static Dictionary<ILocalSymbol, BorrowState> MergePredecessors(
        List<int> preds,
        Dictionary<ILocalSymbol, BorrowState>[] outStates)
    {
        var result = new Dictionary<ILocalSymbol, BorrowState>(SymbolEqualityComparer.Default);
        foreach (int pred in preds)
        {
            foreach (KeyValuePair<ILocalSymbol, BorrowState> kv in outStates[pred])
            {
                if (!result.TryGetValue(kv.Key, out BorrowState existing) || (!existing.IsInvalidated && kv.Value.IsInvalidated))
                {
                    result[kv.Key] = kv.Value;
                }
            }
        }

        return result;
    }

    private static bool StatesEqual(
        Dictionary<ILocalSymbol, BorrowState> a,
        Dictionary<ILocalSymbol, BorrowState> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<ILocalSymbol, BorrowState> kv in a)
        {
            if (!b.TryGetValue(kv.Key, out BorrowState other)
                || !SymbolEqualityComparer.Default.Equals(kv.Value.SourceCollection, other.SourceCollection)
                || kv.Value.IsInvalidated != other.IsInvalidated)
            {
                return false;
            }
        }

        return true;
    }

    private static void SimulateBlock(
        BasicBlock block,
        Dictionary<ILocalSymbol, BorrowState> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        foreach (IOperation op in block.Operations)
        {
            SimulateOperation(op, state, report, context, reported);
        }

        if (block.BranchValue is not null)
        {
            SimulateOperation(block.BranchValue, state, report, context, reported);
        }
    }

    private static void SimulateOperation(
        IOperation operation,
        Dictionary<ILocalSymbol, BorrowState> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        if (operation is ISimpleAssignmentOperation assign)
        {
            // Check right-hand side before updating target borrow
            SimulateOperation(assign.Value, state, report, context, reported);

            if (assign.Target is ILocalReferenceOperation targetLocal)
            {
                if (targetLocal.Local.RefKind != RefKind.None && !assign.IsRef)
                {
                    // Writing through an existing ref local (e.g., r = 42) uses the borrowed reference.
                    CheckInvalidatedBorrowUse(targetLocal, state, report, context, reported);
                    return;
                }

                if (Unwrap(assign.Value) is IInvocationOperation inv
                    && TryGetMarshalBorrowKind(inv.TargetMethod, out string? borrowKind)
                    && inv.Arguments.Length > 0
                    && ExtractCollectionSymbol(inv.Arguments[0].Value) is { } source)
                {
                    state[targetLocal.Local] = new BorrowState(source, borrowKind!, null, null);
                }
                else
                {
                    state.Remove(targetLocal.Local);
                }

                return;
            }

            // Writing through an invalidated borrow (e.g. span[0] = 1) is a use of the borrow.
            CheckInvalidatedBorrowUse(assign.Target, state, report, context, reported);

            if (TryGetCollectionMutation(assign, out ISymbol? mutatedCol, out string? mutName))
            {
                InvalidateBorrowsFor(mutatedCol!, assign.Syntax.GetLocation(), mutName!, state);
            }

            return;
        }

        if (TryGetCollectionMutation(operation, out ISymbol? mutated, out string? mutationName))
        {
            foreach (IOperation child in operation.ChildOperations)
            {
                SimulateOperation(child, state, report, context, reported);
            }

            InvalidateBorrowsFor(mutated!, operation.Syntax.GetLocation(), mutationName!, state);
            return;
        }

        if (operation is ILocalReferenceOperation localRef)
        {
            CheckInvalidatedBorrowUse(localRef, state, report, context, reported);
            return;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            SimulateOperation(child, state, report, context, reported);
        }
    }

    private static void CheckInvalidatedBorrowUse(
        IOperation op,
        Dictionary<ILocalSymbol, BorrowState> state,
        bool report,
        OperationBlockAnalysisContext context,
        HashSet<Location>? reported)
    {
        if (!report || reported is null)
        {
            return;
        }

        foreach (IOperation desc in op.DescendantsAndSelf())
        {
            if (desc is ILocalReferenceOperation localRef
                && state.TryGetValue(localRef.Local, out BorrowState borrow)
                && borrow.IsInvalidated
                && reported.Add(borrow.MutationLocation!))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    CollectionMutationRule,
                    borrow.MutationLocation!,
                    additionalLocations: [localRef.Syntax.GetLocation()],
                    borrow.SourceCollection.Name,
                    borrow.MutationName!,
                    borrow.Kind,
                    localRef.Local.Name));
            }
        }
    }

    private static void InvalidateBorrowsFor(
        ISymbol collection,
        Location mutationLocation,
        string mutationName,
        Dictionary<ILocalSymbol, BorrowState> state)
    {
        var keysToUpdate = new List<ILocalSymbol>();
        foreach (KeyValuePair<ILocalSymbol, BorrowState> kv in state)
        {
            if (SymbolEqualityComparer.Default.Equals(kv.Value.SourceCollection, collection) && !kv.Value.IsInvalidated)
            {
                keysToUpdate.Add(kv.Key);
            }
        }

        foreach (ILocalSymbol key in keysToUpdate)
        {
            BorrowState existing = state[key];
            state[key] = new BorrowState(existing.SourceCollection, existing.Kind, mutationLocation, mutationName);
        }
    }

    private static bool TryGetMarshalBorrowKind(IMethodSymbol method, out string? kind)
    {
        if (method.ContainingType?.ToDisplayString() == "System.Runtime.InteropServices.CollectionsMarshal")
        {
            if (method.Name == "AsSpan")
            {
                kind = "span";
                return true;
            }

            if (method.Name is "GetValueRefOrNullRef" or "GetValueRefOrAddDefault")
            {
                kind = "ref";
                return true;
            }
        }

        kind = null;
        return false;
    }

    private static bool TryGetCollectionMutation(
        IOperation operation,
        out ISymbol? collection,
        out string? mutationName)
        => TryGetCollectionMutation(operation, out collection, out _, out mutationName);

    private static bool TryGetCollectionMutation(
        IOperation operation,
        out ISymbol? collection,
        out IOperation? targetOperation,
        out string? mutationName)
    {
        if (operation is IInvocationOperation inv
            && inv.Instance is not null
            && MutatingMethods.Contains(inv.TargetMethod.Name)
            && ExtractCollectionSymbol(inv.Instance) is { } target)
        {
            collection = target;
            targetOperation = inv.Instance;
            mutationName = $"{inv.TargetMethod.Name}()";
            return true;
        }

        if (operation is IInvocationOperation staticInv
            && staticInv.TargetMethod.Name == "SetCount"
            && staticInv.TargetMethod.ContainingType?.ToDisplayString() == "System.Runtime.InteropServices.CollectionsMarshal"
            && staticInv.Arguments.Length > 0
            && ExtractCollectionSymbol(staticInv.Arguments[0].Value) is { } listTarget)
        {
            collection = listTarget;
            targetOperation = staticInv.Arguments[0].Value;
            mutationName = "CollectionsMarshal.SetCount()";
            return true;
        }

        if (operation is ISimpleAssignmentOperation { Target: IPropertyReferenceOperation { Property.IsIndexer: true, Instance: not null } propRef }
            && ExtractCollectionSymbol(propRef.Instance) is { } dictTarget
            && IsDictionaryType(propRef.Instance.Type))
        {
            collection = dictTarget;
            targetOperation = propRef.Instance;
            mutationName = "indexer assignment";
            return true;
        }

        collection = null;
        targetOperation = null;
        mutationName = null;
        return false;
    }

    private static bool HaveMatchingReceiver(IOperation collectionOp, IOperation? targetOp)
    {
        if (targetOp is null)
        {
            return true;
        }

        if (Unwrap(collectionOp) is not IFieldReferenceOperation colField
            || Unwrap(targetOp) is not IFieldReferenceOperation targetField)
        {
            return true;
        }

        if (colField.Instance is null || targetField.Instance is null)
        {
            return colField.Instance is null && targetField.Instance is null;
        }

        IOperation colInst = Unwrap(colField.Instance);
        IOperation targetInst = Unwrap(targetField.Instance);
        if (colInst is IInstanceReferenceOperation && targetInst is IInstanceReferenceOperation)
        {
            return true;
        }

        ISymbol? colRecv = ExtractCollectionSymbol(colInst);
        ISymbol? targetRecv = ExtractCollectionSymbol(targetInst);
        return colRecv is not null && SymbolEqualityComparer.Default.Equals(colRecv, targetRecv);
    }

    private static bool IsDictionaryType(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        string name = named.OriginalDefinition.ToDisplayString();
        return name is "System.Collections.Generic.Dictionary<TKey, TValue>"
            or "System.Collections.Generic.IDictionary<TKey, TValue>";
    }

    private static ISymbol? ExtractCollectionSymbol(IOperation operation)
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

    private readonly struct BorrowState(
        ISymbol sourceCollection,
        string kind,
        Location? mutationLocation,
        string? mutationName)
    {
        public ISymbol SourceCollection { get; } = sourceCollection;

        public string Kind { get; } = kind;

        public Location? MutationLocation { get; } = mutationLocation;

        public string? MutationName { get; } = mutationName;

        public bool IsInvalidated => MutationLocation is not null;
    }
}
