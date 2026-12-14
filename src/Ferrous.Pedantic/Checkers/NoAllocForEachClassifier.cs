using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

/// <summary>
/// Classifies enumerator allocations in <c>foreach</c> / <c>await foreach</c> loops for
/// <see cref="NoAllocOperationDetector"/>.
/// </summary>
internal static class NoAllocForEachClassifier
{
    public static bool TryDescribeForEach(IForEachLoopOperation forEach, out string description)
    {
        IOperation collection = forEach.Collection;
        while (collection is IConversionOperation { IsImplicit: true } conv)
        {
            collection = conv.Operand;
        }

        ITypeSymbol? collectionType = collection.Type;
        if (collectionType is null or IArrayTypeSymbol
            || collectionType.SpecialType == SpecialType.System_String)
        {
            description = string.Empty;
            return false;
        }

        if (collectionType.TypeKind == TypeKind.Interface)
        {
            description = $"interface foreach over '{collectionType.Name}'";
            return true;
        }

        string methodName = forEach.IsAsynchronous ? "GetAsyncEnumerator" : "GetEnumerator";
        if (collectionType is ITypeParameterSymbol typeParam)
        {
            return TryDescribeTypeParameterForEach(typeParam, methodName, out description);
        }

        ITypeSymbol? enumeratorReturn = FindGetEnumeratorReturnType(collectionType, methodName);
        if (enumeratorReturn is { IsReferenceType: true })
        {
            description = $"foreach allocating enumerator '{enumeratorReturn.Name}'";
            return true;
        }

        if (enumeratorReturn is null && ImplementsEnumerableInterface(collectionType, forEach.IsAsynchronous))
        {
            description = $"explicit interface foreach over '{collectionType.Name}'";
            return true;
        }

        description = string.Empty;
        return false;
    }

    private static bool TryDescribeTypeParameterForEach(ITypeParameterSymbol typeParam, string methodName, out string description)
    {
        foreach (ITypeSymbol constraint in typeParam.ConstraintTypes)
        {
            if (constraint.TypeKind != TypeKind.Interface
                && FindGetEnumeratorReturnType(constraint, methodName) is { IsValueType: true })
            {
                description = string.Empty;
                return false;
            }
        }

        description = $"generic interface foreach over '{typeParam.Name}'";
        return true;
    }

    private static bool ImplementsEnumerableInterface(ITypeSymbol type, bool isAsync)
    {
        foreach (INamedTypeSymbol iface in type.AllInterfaces)
        {
            string name = PedanticSymbolHelpers.GetFullMetadataName(iface);
            if (isAsync)
            {
                if (name == "System.Collections.Generic.IAsyncEnumerable`1")
                {
                    return true;
                }
            }
            else if (name is "System.Collections.IEnumerable" or "System.Collections.Generic.IEnumerable`1")
            {
                return true;
            }
        }

        return false;
    }

    private static ITypeSymbol? FindGetEnumeratorReturnType(ITypeSymbol type, string methodName)
    {
        ITypeSymbol? current = type;
        while (current is not null)
        {
            foreach (ISymbol member in current.GetMembers(methodName))
            {
                if (member is IMethodSymbol { DeclaredAccessibility: Accessibility.Public } method
                    && (method.Parameters.Length == 0
                        || (methodName == "GetAsyncEnumerator" && method.Parameters.Length == 1)))
                {
                    return method.ReturnType;
                }
            }

            current = current.BaseType;
        }

        return null;
    }
}
