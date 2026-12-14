using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Resolves direct and same-syntax-tree transitive <c>[Consuming]</c> / <c>[ConsumesSelf]</c>
/// argument consumption for <see cref="OwnershipAnalyzer"/>.
/// </summary>
internal static class ConsumingHelperInspector
{
    public static void ApplyConsumingArguments(
        IMethodSymbol? targetMethod,
        ImmutableArray<IArgumentOperation> arguments,
        SemanticModel? semanticModel,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        string consumer,
        Dictionary<ISymbol, MoveInfo> state,
        Dictionary<ISymbol, ISymbol> aliases)
    {
        if (consumingAttr is null && consumesSelfAttr is null)
        {
            return;
        }

        foreach (IArgumentOperation arg in arguments)
        {
            if (arg.Parameter is null)
            {
                continue;
            }

            bool isDirectlyConsuming = consumingAttr is not null && HasAttribute(arg.Parameter, consumingAttr);
            bool isTransitivelyConsuming = !isDirectlyConsuming
                && targetMethod is not null
                && semanticModel is not null
                && HelperConsumesParameter(
                    targetMethod.OriginalDefinition,
                    arg.Parameter.Ordinal,
                    semanticModel,
                    consumingAttr,
                    consumesSelfAttr,
                    new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default),
                    depth: 0);

            if (isDirectlyConsuming || isTransitivelyConsuming)
            {
                ISymbol? argSym = TryGetTrackedSymbol(UnwrapConversions(arg.Value));
                if (argSym is not null)
                {
                    MoveDataflowState.MarkMoved(argSym, new MoveInfo(MoveState.Moved, arg.Syntax.GetLocation(), consumer), state, aliases);
                }
            }
        }
    }

    public static ISymbol? TryGetTrackedSymbol(IOperation operation) => operation switch
    {
        ILocalReferenceOperation localRef => localRef.Local,
        IParameterReferenceOperation paramRef => paramRef.Parameter,
        _ => null,
    };

    public static IOperation UnwrapConversions(IOperation operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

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

    private static bool HelperConsumesParameter(
        IMethodSymbol method,
        int paramOrdinal,
        SemanticModel semanticModel,
        INamedTypeSymbol? consumingAttr,
        INamedTypeSymbol? consumesSelfAttr,
        HashSet<IMethodSymbol> visited,
        int depth)
    {
        if (depth > 4 || paramOrdinal < 0 || paramOrdinal >= method.Parameters.Length
            || method.DeclaringSyntaxReferences.Length == 0 || !visited.Add(method))
        {
            return false;
        }

        IParameterSymbol param = method.Parameters[paramOrdinal];
        foreach (SyntaxReference syntaxRef in method.DeclaringSyntaxReferences)
        {
            SyntaxNode decl = syntaxRef.GetSyntax();
            if (decl.SyntaxTree != semanticModel.SyntaxTree)
            {
                continue;
            }

            foreach (InvocationExpressionSyntax call in decl.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (semanticModel.GetOperation(call) is not IInvocationOperation inv)
                {
                    continue;
                }

                if (consumesSelfAttr is not null
                    && inv.Instance is not null
                    && HasAttribute(inv.TargetMethod, consumesSelfAttr)
                    && SymbolEqualityComparer.Default.Equals(TryGetTrackedSymbol(UnwrapConversions(inv.Instance)), param))
                {
                    return true;
                }

                foreach (IArgumentOperation innerArg in inv.Arguments)
                {
                    if (innerArg.Parameter is null
                        || !SymbolEqualityComparer.Default.Equals(TryGetTrackedSymbol(UnwrapConversions(innerArg.Value)), param))
                    {
                        continue;
                    }

                    if ((consumingAttr is not null && HasAttribute(innerArg.Parameter, consumingAttr))
                        || HelperConsumesParameter(
                            inv.TargetMethod.OriginalDefinition,
                            innerArg.Parameter.Ordinal,
                            semanticModel,
                            consumingAttr,
                            consumesSelfAttr,
                            visited,
                            depth + 1))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }
}
