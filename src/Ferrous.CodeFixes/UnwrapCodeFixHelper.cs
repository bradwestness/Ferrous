using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Pedantic;

/// <summary>
/// Helpers for <c>FE0401</c> (<c>.Unwrap()</c>/<c>.Expect()</c>) code fixes, providing
/// <c>Match(...)</c> scaffolding and Rust <c>?</c>-style early-return error propagation.
/// </summary>
internal static class UnwrapCodeFixHelper
{
    public static async Task<Document> ReplaceWithMatchAsync(
        Document document,
        InvocationExpressionSyntax invocation,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        SemanticModel? semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || semanticModel is null || invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return document;
        }

        ITypeSymbol? receiverType = semanticModel.GetTypeInfo(memberAccess.Expression, cancellationToken).Type;
        string? origName = receiverType?.OriginalDefinition?.ToDisplayString();

        string matchCall = origName == "Ferrous.Results.Option<T>"
            ? $"{memberAccess.Expression}.Match(onSome: static v => v, onNone: static () => default)"
            : $"{memberAccess.Expression}.Match(onOk: static v => v, onErr: static _ => default)";

        ExpressionSyntax replacement = SyntaxFactory.ParseExpression(matchCall).WithTriviaFrom(invocation);
        return document.WithSyntaxRoot(root.ReplaceNode(invocation, replacement));
    }

    public static bool CanPropagateInResultMethod(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        CancellationToken cancellationToken,
        out LocalDeclarationStatementSyntax? localDecl,
        out string? resultTypeName)
    {
        localDecl = null;
        resultTypeName = null;

        if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return false;
        }

        if (invocation.Parent is not EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }
            || declarator.Parent is not VariableDeclarationSyntax { Variables.Count: 1, Parent: LocalDeclarationStatementSyntax decl }
            || decl.Parent is not BlockSyntax)
        {
            return false;
        }

        ITypeSymbol? receiverType = semanticModel.GetTypeInfo(memberAccess.Expression, cancellationToken).Type;
        if (receiverType?.OriginalDefinition?.ToDisplayString() != "Ferrous.Results.Result<T, TError>")
        {
            return false;
        }

        MethodDeclarationSyntax? methodDecl = decl.FirstAncestorOrSelf<MethodDeclarationSyntax>();
        if (methodDecl is null)
        {
            return false;
        }

        IMethodSymbol? methodSymbol = semanticModel.GetDeclaredSymbol(methodDecl, cancellationToken);
        if (methodSymbol is null)
        {
            return false;
        }

        INamedTypeSymbol? returnResultType = UnwrapResultReturnType(methodSymbol.ReturnType);
        if (returnResultType is null)
        {
            return false;
        }

        localDecl = decl;
        resultTypeName = returnResultType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        return true;
    }

    public static async Task<Document> PropagateErrorWithEarlyReturnAsync(
        Document document,
        LocalDeclarationStatementSyntax localDecl,
        InvocationExpressionSyntax invocation,
        string resultTypeName,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return document;
        }

        string varName = localDecl.Declaration.Variables[0].Identifier.ValueText;
        string receiver = memberAccess.Expression.ToString();
        string guardCode = $"if (!{receiver}.TryGetOk(out var {varName})) {{ return {resultTypeName}.Err({receiver}.TryGetErr(out var err) ? err : default!); }}";

        StatementSyntax guardStatement = SyntaxFactory.ParseStatement(guardCode)
            .WithLeadingTrivia(localDecl.GetLeadingTrivia())
            .WithTrailingTrivia(localDecl.GetTrailingTrivia());

        return document.WithSyntaxRoot(root.ReplaceNode(localDecl, guardStatement));
    }

    private static INamedTypeSymbol? UnwrapResultReturnType(ITypeSymbol returnType)
    {
        if (returnType is not INamedTypeSymbol named)
        {
            return null;
        }

        string orig = named.OriginalDefinition.ToDisplayString();
        if (orig == "Ferrous.Results.Result<T, TError>")
        {
            return named;
        }

        if (orig is "System.Threading.Tasks.Task<TResult>" or "System.Threading.Tasks.ValueTask<TResult>"
            && named.TypeArguments.Length == 1
            && named.TypeArguments[0] is INamedTypeSymbol inner
            && inner.OriginalDefinition.ToDisplayString() == "Ferrous.Results.Result<T, TError>")
        {
            return inner;
        }

        return null;
    }
}
