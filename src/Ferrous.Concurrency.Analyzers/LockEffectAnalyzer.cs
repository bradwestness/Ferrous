using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

internal sealed class MethodLockEffect(ImmutableArray<ISymbol> acquired, ImmutableArray<ISymbol> released)
{
    public static readonly MethodLockEffect Empty = new([], []);

    public ImmutableArray<ISymbol> Acquired { get; } = acquired;

    public ImmutableArray<ISymbol> Released { get; } = released;

    public bool IsEmpty => Acquired.IsEmpty && Released.IsEmpty;
}

/// <summary>
/// Recognizes synchronous lock acquire/release calls (<c>Monitor</c>, <c>ReaderWriterLockSlim</c>,
/// <c>SpinLock</c>, <c>Mutex</c>, <c>Lock</c>) and computes per-method lock effects for
/// <see cref="LockAcrossAwaitAnalyzer"/>.
/// </summary>
internal static class LockEffectAnalyzer
{
    public static MethodLockEffect ComputeMethodLockEffect(IOperation bodyOp)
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

    public static void ApplyHelperEffect(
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

    public static void ApplyMethodEffect(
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

    public static ISymbol? TryGetAcquireSymbol(IOperation operation)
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

    public static ISymbol? TryGetReleaseSymbol(IInvocationOperation inv)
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

    public static ISymbol? ExtractSymbol(IOperation operation)
    {
        return Unwrap(operation) switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation param => param.Parameter,
            IFieldReferenceOperation field => field.Field,
            _ => null,
        };
    }

    public static IOperation Unwrap(IOperation operation)
    {
        IOperation current = operation;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current;
    }
}
