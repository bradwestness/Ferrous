using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.States;

/// <summary>
/// Roslyn code fix provider for <see cref="TypestateAnalyzer.MissingConsumesSelfDiagnosticId"/> (<c>FE0301</c>)
/// that annotates the typestate transition method with <c>[ConsumesSelf]</c>.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(TypestateCodeFixProvider))]
[Shared]
public sealed class TypestateCodeFixProvider : CodeFixProvider
{
    /// <summary>
    /// Equivalence key for adding <c>[ConsumesSelf]</c>.
    /// </summary>
    public const string EquivalenceKey = "Ferrous.AddConsumesSelfAttribute";

    /// <summary>
    /// Equivalence key for capturing a discarded typestate transition (<c>FE0302</c>).
    /// </summary>
    public const string CaptureTransitionEquivalenceKey = "Ferrous.CaptureTypestateTransition";

    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds => [
        TypestateAnalyzer.MissingConsumesSelfDiagnosticId,
        TypestateAnalyzer.DiscardedTransitionDiagnosticId,
    ];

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

        if (diagnostic.Id == TypestateAnalyzer.DiscardedTransitionDiagnosticId)
        {
            ExpressionStatementSyntax? exprStmt = node.FirstAncestorOrSelf<ExpressionStatementSyntax>();
            if (exprStmt is not null)
            {
                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Capture transitioned state in 'var next'",
                        createChangedDocument: ct => CaptureTransitionAsync(context.Document, exprStmt, ct),
                        equivalenceKey: CaptureTransitionEquivalenceKey),
                    diagnostic);
            }

            return;
        }

        MethodDeclarationSyntax? method = node.FirstAncestorOrSelf<MethodDeclarationSyntax>();
        if (method is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Add [ConsumesSelf] attribute",
                createChangedDocument: ct => AddConsumesSelfAsync(context.Document, method, ct),
                equivalenceKey: EquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> CaptureTransitionAsync(
        Document document,
        ExpressionStatementSyntax exprStmt,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        StatementSyntax captured = SyntaxFactory.ParseStatement($"var next = {exprStmt.Expression.WithoutTrivia()};")
            .WithLeadingTrivia(exprStmt.GetLeadingTrivia())
            .WithTrailingTrivia(exprStmt.GetTrailingTrivia());

        return document.WithSyntaxRoot(root.ReplaceNode(exprStmt, captured));
    }

    private static async Task<Document> AddConsumesSelfAsync(
        Document document,
        MethodDeclarationSyntax method,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        SyntaxTriviaList leadingTrivia = method.GetLeadingTrivia();
        AttributeListSyntax attributeList = SyntaxFactory.AttributeList(
            SyntaxFactory.SingletonSeparatedList(
                SyntaxFactory.Attribute(SyntaxFactory.IdentifierName("ConsumesSelf"))))
            .WithLeadingTrivia(leadingTrivia)
            .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed);

        SyntaxTriviaList indentOnly = SyntaxFactory.TriviaList(
            leadingTrivia.Where(static t => t.IsKind(SyntaxKind.WhitespaceTrivia)));

        MethodDeclarationSyntax updatedMethod = method
            .WithLeadingTrivia(indentOnly)
            .AddAttributeLists(attributeList);

        // Place the newly added attribute list at the start if there were existing attributes
        if (method.AttributeLists.Count > 0)
        {
            updatedMethod = method.WithAttributeLists(method.AttributeLists.Add(
                SyntaxFactory.AttributeList(
                    SyntaxFactory.SingletonSeparatedList(
                        SyntaxFactory.Attribute(SyntaxFactory.IdentifierName("ConsumesSelf"))))
                .WithLeadingTrivia(indentOnly)
                .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)));
        }

        SyntaxNode newRoot = root.ReplaceNode(method, updatedMethod);
        return document.WithSyntaxRoot(newRoot);
    }
}
