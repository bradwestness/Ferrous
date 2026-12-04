using Microsoft.CodeAnalysis;

namespace Ferrous.Pedantic.Checkers;

internal static class PedanticSymbolHelpers
{
    public static bool HasAttribute(ISymbol symbol, INamedTypeSymbol attributeSymbol)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, attributeSymbol))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsInNoThrowOrResultMethod(
        ISymbol containingSymbol,
        INamedTypeSymbol? noThrowAttr,
        INamedTypeSymbol? resultType)
    {
        if (containingSymbol is not IMethodSymbol method)
        {
            return false;
        }

        if (noThrowAttr is not null
            && (HasAttribute(method, noThrowAttr)
                || (method.AssociatedSymbol is { } associated && HasAttribute(associated, noThrowAttr))))
        {
            return true;
        }

        return resultType is not null
            && method.ReturnType is INamedTypeSymbol ret
            && SymbolEqualityComparer.Default.Equals(ret.OriginalDefinition, resultType);
    }

    public static bool IsInAttributeScope(ISymbol symbol, INamedTypeSymbol? attr, bool checkContainingType)
    {
        if (attr is null)
        {
            return false;
        }

        if (HasAttribute(symbol, attr))
        {
            return true;
        }

        if (symbol is IMethodSymbol { AssociatedSymbol: { } associated } && HasAttribute(associated, attr))
        {
            return true;
        }

        return checkContainingType && symbol.ContainingType is not null && HasAttribute(symbol.ContainingType, attr);
    }

    public static string GetFullMetadataName(INamedTypeSymbol symbol)
    {
        INamespaceSymbol? ns = symbol.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace)
        {
            return symbol.MetadataName;
        }

        return ns.ToDisplayString() + "." + symbol.MetadataName;
    }
}
