using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// Type-inspection helpers for <see cref="ConcurrencyAnalyzer"/>, including bounded recursive
/// <c>!Send</c> (<c>[ThreadConfined]</c> / thread-unsafe collection) field propagation.
/// </summary>
internal static class ConcurrencyTypeInspector
{
    private const string ThreadConfinedAttributeFullName = "Ferrous.ThreadConfinedAttribute";
    private const int MaxFieldRecursionDepth = 4;

    private static readonly ImmutableHashSet<string> ThreadUnsafeCollectionTypes = ImmutableHashSet.Create(
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.Queue`1",
        "System.Collections.Generic.Stack`1",
        "System.Collections.Generic.LinkedList`1",
        "System.Collections.Generic.SortedDictionary`2",
        "System.Collections.Generic.SortedSet`1");

    private static readonly ImmutableHashSet<string> StrictThreadUnsafeTypes = ImmutableHashSet.Create(
        "System.Text.StringBuilder",
        "System.Memory`1",
        "Microsoft.EntityFrameworkCore.DbContext");

    private static readonly ImmutableHashSet<string> SynchronizationFieldTypes = ImmutableHashSet.Create(
        "System.Threading.Lock",
        "System.Threading.SemaphoreSlim",
        "System.Threading.ReaderWriterLockSlim",
        "System.Threading.Mutex",
        "System.Threading.SpinLock",
        "Ferrous.Concurrency.Mutex`1",
        "Ferrous.Concurrency.AsyncMutex`1",
        "Ferrous.Concurrency.RwLock`1");

    private static readonly ImmutableHashSet<string> ThreadSafeWrapperTypes = ImmutableHashSet.Create(
        "Ferrous.Concurrency.Mutex`1",
        "Ferrous.Concurrency.AsyncMutex`1",
        "Ferrous.Concurrency.RwLock`1",
        "Ferrous.Concurrency.OnceLock`1",
        "Ferrous.Concurrency.TypedChannel`1",
        "Ferrous.Concurrency.TaskScope");

    public static bool IsThreadConfined(ITypeSymbol type, ConcurrentDictionary<ITypeSymbol, bool> cache)
    {
        if (cache.TryGetValue(type, out bool cached))
        {
            return cached;
        }

        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        bool result = IsThreadConfinedCore(type, visited, depth: 0);
        cache[type] = result;
        return result;
    }

    public static bool IsExplicitlyThreadConfined(ITypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (HasAttribute(current, ThreadConfinedAttributeFullName) || IsStrictThreadUnsafeType(current))
            {
                return true;
            }
        }

        foreach (var iface in type.AllInterfaces)
        {
            if (HasAttribute(iface, ThreadConfinedAttributeFullName))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsKnownThreadUnsafeCollection(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        string metadataName = GetFullMetadataName(named.OriginalDefinition);
        return ThreadUnsafeCollectionTypes.Contains(metadataName);
    }

    public static bool IsMutableCollectionOrArray(ITypeSymbol type)
    {
        return type is IArrayTypeSymbol || IsKnownThreadUnsafeType(type);
    }

    public static bool HasAttribute(ISymbol symbol, string fullName)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == fullName)
            {
                return true;
            }
        }

        return false;
    }

    public static string GetFullMetadataName(INamedTypeSymbol symbol)
    {
        var ns = symbol.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace)
        {
            return symbol.MetadataName;
        }

        return ns.ToDisplayString() + "." + symbol.MetadataName;
    }

    private static bool IsThreadConfinedCore(ITypeSymbol type, HashSet<ITypeSymbol> visited, int depth)
    {
        if (!visited.Add(type))
        {
            return false;
        }

        if (IsKnownThreadSafeWrapper(type))
        {
            return false;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (HasAttribute(current, ThreadConfinedAttributeFullName) || IsKnownThreadUnsafeType(current))
            {
                return true;
            }
        }

        foreach (var iface in type.AllInterfaces)
        {
            if (HasAttribute(iface, ThreadConfinedAttributeFullName))
            {
                return true;
            }
        }

        if (depth >= MaxFieldRecursionDepth || !ShouldInspectFields(type))
        {
            return false;
        }

        bool hasSyncField = HasSynchronizationField(type);
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: false, IsConst: false } field)
            {
                if (hasSyncField)
                {
                    if (IsExplicitlyThreadConfined(field.Type))
                    {
                        return true;
                    }
                }
                else if (IsThreadConfinedCore(field.Type, visited, depth + 1))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasSynchronizationField(ITypeSymbol type)
    {
        for (var cur = type; cur is not null; cur = cur.BaseType)
        {
            foreach (ISymbol member in cur.GetMembers())
            {
                if (member is IFieldSymbol { IsStatic: false, IsConst: false } field)
                {
                    if (field.Type is INamedTypeSymbol named
                        && SynchronizationFieldTypes.Contains(GetFullMetadataName(named.OriginalDefinition)))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool ShouldInspectFields(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        if (named.SpecialType != SpecialType.None
            || named.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            return false;
        }

        string? ns = named.ContainingNamespace?.ToDisplayString();
        if (ns is not null
            && (ns == "System"
                || ns.StartsWith("System.", System.StringComparison.Ordinal)
                || ns.StartsWith("Microsoft.", System.StringComparison.Ordinal)
                || ns == "Ferrous.Concurrency"))
        {
            return false;
        }

        return true;
    }

    private static bool IsKnownThreadSafeWrapper(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        string metadataName = GetFullMetadataName(named.OriginalDefinition);
        return ThreadSafeWrapperTypes.Contains(metadataName);
    }

    private static bool IsStrictThreadUnsafeType(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        string metadataName = GetFullMetadataName(named.OriginalDefinition);
        return StrictThreadUnsafeTypes.Contains(metadataName);
    }

    private static bool IsKnownThreadUnsafeType(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        string metadataName = GetFullMetadataName(named.OriginalDefinition);
        return ThreadUnsafeCollectionTypes.Contains(metadataName)
            || StrictThreadUnsafeTypes.Contains(metadataName);
    }
}
