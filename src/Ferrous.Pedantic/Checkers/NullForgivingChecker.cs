using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ferrous.Pedantic.Checkers;

/// <summary>
/// Implements <c>FE0406</c> (null-forgiving operator <c>!</c>), exempting LINQ expression trees
/// and providing tailored guidance for <c>Try*</c> <c>out</c>-parameter null sentinels.
/// </summary>
internal static class NullForgivingChecker
{
    public static void AnalyzeNullForgiving(SyntaxNodeAnalysisContext context, DiagnosticDescriptor rule)
    {
        if (IsInsideExpressionTree(context.Node, context.SemanticModel, context.CancellationToken))
        {
            return;
        }

        string help = IsTryOutNullSentinel(context.Node, context.ContainingSymbol, context.SemanticModel, context.CancellationToken)
            ? "annotate the 'out' parameter with '[MaybeNullWhen(false)]' instead of suppressing nullability with '!'"
            : "validate for null explicitly, use pattern matching, or return 'Option<T>'";

        context.ReportDiagnostic(Diagnostic.Create(
            rule,
            context.Node.GetLocation(),
            context.Node.ToString(),
            help));
    }

    private static bool IsInsideExpressionTree(SyntaxNode node, SemanticModel semanticModel, CancellationToken ct)
    {
        for (SyntaxNode? cur = node.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is AnonymousFunctionExpressionSyntax lambda)
            {
                if (IsExpressionTreeType(semanticModel.GetTypeInfo(lambda, ct).ConvertedType))
                {
                    return true;
                }
            }
            else if (cur is QueryClauseSyntax or SelectOrGroupClauseSyntax)
            {
                if (IsQueryClauseExpressionTree(cur, semanticModel, ct))
                {
                    return true;
                }
            }
            else if (cur is MemberDeclarationSyntax)
            {
                break;
            }
        }

        return false;
    }

    private static bool IsQueryClauseExpressionTree(SyntaxNode clause, SemanticModel semanticModel, CancellationToken ct)
    {
        if (clause is QueryClauseSyntax queryClause)
        {
            QueryClauseInfo info = semanticModel.GetQueryClauseInfo(queryClause, ct);
            if (HasExpressionTreeParameter(info.OperationInfo.Symbol as IMethodSymbol)
                || HasExpressionTreeParameter(info.CastInfo.Symbol as IMethodSymbol))
            {
                return true;
            }
        }
        else if (clause is SelectOrGroupClauseSyntax selectOrGroup)
        {
            if (HasExpressionTreeParameter(semanticModel.GetSymbolInfo(selectOrGroup, ct).Symbol as IMethodSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasExpressionTreeParameter(IMethodSymbol? method)
    {
        if (method is null)
        {
            return false;
        }

        foreach (IParameterSymbol param in method.Parameters)
        {
            if (IsExpressionTreeType(param.Type))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExpressionTreeType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { OriginalDefinition.MetadataName: "Expression`1" } named
            && named.ContainingNamespace?.ToDisplayString() == "System.Linq.Expressions";
    }

    private static bool IsTryOutNullSentinel(
        SyntaxNode node,
        ISymbol? containingSymbol,
        SemanticModel semanticModel,
        CancellationToken ct)
    {
        if (containingSymbol is not IMethodSymbol { ReturnType.SpecialType: SpecialType.System_Boolean })
        {
            return false;
        }

        if (node is not PostfixUnaryExpressionSyntax postfix)
        {
            return false;
        }

        // Pattern 1: outParam = null!; or outParam = default!;
        if (postfix.Parent is AssignmentExpressionSyntax assign
            && assign.Right == postfix
            && postfix.Operand is LiteralExpressionSyntax
            {
                RawKind: (int)SyntaxKind.NullLiteralExpression or (int)SyntaxKind.DefaultLiteralExpression,
            }
                or DefaultExpressionSyntax)
        {
            ISymbol? targetSymbol = semanticModel.GetSymbolInfo(assign.Left, ct).Symbol;
            if (targetSymbol is IParameterSymbol { RefKind: RefKind.Out })
            {
                return true;
            }
        }

        // Pattern 2: TryGetValue(key, out next!)
        if (postfix.Parent is ArgumentSyntax arg
            && arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword))
        {
            ISymbol? argSymbol = semanticModel.GetSymbolInfo(postfix.Operand, ct).Symbol;
            if (argSymbol is IParameterSymbol { RefKind: RefKind.Out })
            {
                return true;
            }
        }

        return false;
    }
}
