using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Annotations;

/// <summary>
/// Roslyn code fix provider for <see cref="MustUseAnalyzer.DiagnosticId"/> (<c>FE0001</c>)
/// that inserts an explicit discard (<c>_ = ...</c>).
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(MustUseCodeFixProvider))]
[Shared]
public sealed class MustUseCodeFixProvider : CodeFixProvider
{
    /// <summary>
    /// Equivalence key for the explicit-discard code fix.
    /// </summary>
    public const string EquivalenceKey = "Ferrous.InsertExplicitDiscard";

    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds => [MustUseAnalyzer.DiagnosticId];

    /// <inheritdoc />
    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    /// <inheritdoc />
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        SyntaxNode? root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return;
        }

        Diagnostic diagnostic = context.Diagnostics[0];
        SyntaxNode node = root.FindNode(diagnostic.Location.SourceSpan);
        ExpressionStatementSyntax? statement = node.FirstAncestorOrSelf<ExpressionStatementSyntax>();
        if (statement is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Explicitly discard value with '_ = ...'",
                createChangedDocument: ct => InsertDiscardAsync(context.Document, statement, ct),
                equivalenceKey: EquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> InsertDiscardAsync(
        Document document,
        ExpressionStatementSyntax statement,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        AssignmentExpressionSyntax discardAssignment = SyntaxFactory.AssignmentExpression(
            SyntaxKind.SimpleAssignmentExpression,
            SyntaxFactory.IdentifierName("_").WithTrailingTrivia(SyntaxFactory.Space),
            SyntaxFactory.Token(SyntaxKind.EqualsToken).WithTrailingTrivia(SyntaxFactory.Space),
            statement.Expression.WithoutLeadingTrivia());

        ExpressionStatementSyntax updated = statement
            .WithExpression(discardAssignment)
            .WithLeadingTrivia(statement.GetLeadingTrivia())
            .WithTrailingTrivia(statement.GetTrailingTrivia());

        SyntaxNode newRoot = root.ReplaceNode(statement, updated);
        return document.WithSyntaxRoot(newRoot);
    }
}
