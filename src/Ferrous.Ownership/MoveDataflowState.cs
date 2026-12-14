using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

internal enum MoveState
{
    Live = 0,
    MaybeMoved = 1,
    Moved = 2,
}

internal readonly struct MoveInfo(MoveState state, Location? moveSite, string? consumerName)
{
    public static readonly MoveInfo Live = new(MoveState.Live, null, null);

    public MoveState State { get; } = state;

    public Location? MoveSite { get; } = moveSite;

    public string? ConsumerName { get; } = consumerName;
}

/// <summary>
/// Dataflow lattice join, predecessor wiring, alias tracking, and diagnostic message formatting
/// for <see cref="OwnershipAnalyzer"/>.
/// </summary>
internal static class MoveDataflowState
{
    public static void AddBranchPredecessors(ControlFlowBranch? branch, int sourceOrdinal, List<int>[] predecessors)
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

    public static Dictionary<ISymbol, MoveInfo> MergePredecessors(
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

    public static MoveInfo Join(MoveInfo a, MoveInfo b)
    {
        MoveState joinedState = a.State == b.State ? a.State : MoveState.MaybeMoved;
        Location? moveSite = a.MoveSite ?? b.MoveSite;
        string? consumer = a.ConsumerName ?? b.ConsumerName;
        return new MoveInfo(joinedState, moveSite, consumer);
    }

    public static bool StatesEqual(Dictionary<ISymbol, MoveInfo> a, Dictionary<ISymbol, MoveInfo> b)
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

    public static void UpdateAlias(ISymbol target, IOperation value, Dictionary<ISymbol, ISymbol> aliases)
    {
        ISymbol? source = ConsumingHelperInspector.TryGetTrackedSymbol(ConsumingHelperInspector.UnwrapConversions(value));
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

    public static void MarkMoved(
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

    public static string FormatMoveDetail(MoveInfo info)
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
}
