using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn code fix provider for <c>Ferrous.Pedantic</c> diagnostics:
/// <list type="bullet">
///   <item><description><c>FE0400</c>: Scaffold missing <c>enum</c> switch expression arms.</description></item>
///   <item><description><c>FE0401</c>: Replace <c>.Unwrap()</c>/<c>.Expect(...)</c> with <c>.UnwrapOr(default)</c>.</description></item>
///   <item><description><c>FE0403</c>: Convert capturing <c>ScopeGuard.Defer(() =&gt; ...)</c> to zero-allocation <c>ScopeGuard.Defer(state, static s =&gt; ...)</c>.</description></item>
/// </list>
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(PedanticCodeFixProvider))]
[Shared]
public sealed class PedanticCodeFixProvider : CodeFixProvider
{
    /// <summary>Equivalence key for scaffolding missing switch arms.</summary>
    public const string ExhaustiveSwitchEquivalenceKey = "Ferrous.ScaffoldSwitchArms";

    /// <summary>Equivalence key for replacing Unwrap/Expect with UnwrapOr.</summary>
    public const string ReplaceUnwrapEquivalenceKey = "Ferrous.ReplaceUnwrapWithUnwrapOr";

    /// <summary>Equivalence key for replacing Unwrap/Expect with Match(...).</summary>
    public const string ReplaceUnwrapWithMatchEquivalenceKey = "Ferrous.ReplaceUnwrapWithMatch";

    /// <summary>Equivalence key for propagating a Result error with an early return.</summary>
    public const string PropagateResultErrorEquivalenceKey = "Ferrous.PropagateResultError";

    /// <summary>Equivalence key for converting capturing ScopeGuard.Defer to stateful static lambda.</summary>
    public const string StatefulDeferEquivalenceKey = "Ferrous.ConvertToStatefulDefer";

    /// <summary>Equivalence key for discarding an unawaited Task/ValueTask.</summary>
    public const string DiscardUnawaitedTaskEquivalenceKey = "Ferrous.DiscardUnawaitedTask";

    /// <summary>Equivalence key for awaiting an unawaited Task/ValueTask.</summary>
    public const string AwaitUnawaitedTaskEquivalenceKey = "Ferrous.AwaitUnawaitedTask";

    /// <summary>Equivalence key for replacing a throwing BCL call with a Try/OrDefault variant.</summary>
    public const string ReplaceThrowingBclEquivalenceKey = "Ferrous.ReplaceThrowingBclCall";

    /// <summary>Equivalence key for converting a leaked disposable local declaration to 'using var'.</summary>
    public const string AddUsingDeclarationEquivalenceKey = "Ferrous.AddUsingDeclaration";

    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds => [
        PedanticAnalyzer.ExhaustiveEnumDiagnosticId,
        PedanticAnalyzer.UnwrapUsedDiagnosticId,
        PedanticAnalyzer.CapturingScopeGuardClosureDiagnosticId,
        PedanticAnalyzer.UnawaitedTaskDiagnosticId,
        PedanticSafetyAnalyzer.ThrowingBclCallDiagnosticId,
        ResourceLeakAnalyzer.ResourceLeakDiagnosticId,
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
        SyntaxNode node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);

        if (diagnostic.Id == PedanticAnalyzer.ExhaustiveEnumDiagnosticId)
        {
            SwitchExpressionSyntax? switchExpr = node.FirstAncestorOrSelf<SwitchExpressionSyntax>();
            if (switchExpr is not null)
            {
                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Add missing switch arms",
                        createChangedDocument: ct => ExhaustiveSwitchCodeFixHelper.AddMissingSwitchExpressionArmsAsync(context.Document, switchExpr, ct),
                        equivalenceKey: ExhaustiveSwitchEquivalenceKey),
                    diagnostic);
            }
            else if (node.FirstAncestorOrSelf<SwitchStatementSyntax>() is { } switchStmt)
            {
                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Add missing switch cases",
                        createChangedDocument: ct => ExhaustiveSwitchCodeFixHelper.AddMissingSwitchStatementCasesAsync(context.Document, switchStmt, ct),
                        equivalenceKey: ExhaustiveSwitchEquivalenceKey),
                    diagnostic);
            }
        }
        else if (diagnostic.Id == PedanticAnalyzer.UnwrapUsedDiagnosticId)
        {
            InvocationExpressionSyntax? invocation = node.FirstAncestorOrSelf<InvocationExpressionSyntax>();
            if (invocation?.Expression is MemberAccessExpressionSyntax)
            {
                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Replace with 'UnwrapOr(default)'",
                        createChangedDocument: ct => ReplaceUnwrapAsync(context.Document, invocation, ct),
                        equivalenceKey: ReplaceUnwrapEquivalenceKey),
                    diagnostic);

                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Replace with 'Match(...)'",
                        createChangedDocument: ct => UnwrapCodeFixHelper.ReplaceWithMatchAsync(context.Document, invocation, ct),
                        equivalenceKey: ReplaceUnwrapWithMatchEquivalenceKey),
                    diagnostic);

                SemanticModel? semanticModel = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
                if (semanticModel is not null
                    && UnwrapCodeFixHelper.CanPropagateInResultMethod(
                        invocation,
                        semanticModel,
                        context.CancellationToken,
                        out LocalDeclarationStatementSyntax? localDecl,
                        out string? resultTypeName))
                {
                    context.RegisterCodeFix(
                        CodeAction.Create(
                            title: "Propagate error with early return",
                            createChangedDocument: ct => UnwrapCodeFixHelper.PropagateErrorWithEarlyReturnAsync(
                                context.Document, localDecl!, invocation, resultTypeName!, ct),
                            equivalenceKey: PropagateResultErrorEquivalenceKey),
                        diagnostic);
                }
            }
        }
        else if (diagnostic.Id == PedanticAnalyzer.CapturingScopeGuardClosureDiagnosticId)
        {
            InvocationExpressionSyntax? invocation = node.FirstAncestorOrSelf<InvocationExpressionSyntax>();
            LambdaExpressionSyntax? lambda = node.FirstAncestorOrSelf<LambdaExpressionSyntax>();
            if (invocation is not null && lambda is not null)
            {
                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Convert to zero-allocation 'ScopeGuard.Defer(state, static s => ...)'",
                        createChangedDocument: ct => ConvertToStatefulDeferAsync(context.Document, invocation, lambda, ct),
                        equivalenceKey: StatefulDeferEquivalenceKey),
                    diagnostic);
            }
        }
        else if (diagnostic.Id == PedanticAnalyzer.UnawaitedTaskDiagnosticId)
        {
            ExpressionStatementSyntax? stmt = node.FirstAncestorOrSelf<ExpressionStatementSyntax>();
            if (stmt is not null)
            {
                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Explicitly discard unawaited task with '_ = ...'",
                        createChangedDocument: ct => DiscardUnawaitedTaskAsync(context.Document, stmt, ct),
                        equivalenceKey: DiscardUnawaitedTaskEquivalenceKey),
                    diagnostic);

                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Add 'await'",
                        createChangedDocument: ct => AwaitUnawaitedTaskAsync(context.Document, stmt, ct),
                        equivalenceKey: AwaitUnawaitedTaskEquivalenceKey),
                    diagnostic);
            }
        }
        else if (diagnostic.Id == PedanticSafetyAnalyzer.ThrowingBclCallDiagnosticId)
        {
            InvocationExpressionSyntax? invocation = node.FirstAncestorOrSelf<InvocationExpressionSyntax>();
            if (invocation?.Expression is MemberAccessExpressionSyntax memberAccess
                && memberAccess.Name.Identifier.ValueText is "First" or "Single" or "Last" or "ElementAt")
            {
                string safeName = memberAccess.Name.Identifier.ValueText + "OrDefault";
                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: $"Replace with '{safeName}()'",
                        createChangedDocument: ct => RenameInvocationAsync(context.Document, invocation, safeName, ct),
                        equivalenceKey: ReplaceThrowingBclEquivalenceKey),
                    diagnostic);
            }
        }
        else if (diagnostic.Id == ResourceLeakAnalyzer.ResourceLeakDiagnosticId)
        {
            LocalDeclarationStatementSyntax? localDecl = node.FirstAncestorOrSelf<LocalDeclarationStatementSyntax>();
            if (localDecl is not null && !localDecl.UsingKeyword.IsKind(SyntaxKind.UsingKeyword))
            {
                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Convert to 'using' declaration",
                        createChangedDocument: ct => AddUsingKeywordAsync(context.Document, localDecl, ct),
                        equivalenceKey: AddUsingDeclarationEquivalenceKey),
                    diagnostic);
            }
        }
    }

    private static async Task<Document> ReplaceUnwrapAsync(
        Document document,
        InvocationExpressionSyntax invocation,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return document;
        }

        MemberAccessExpressionSyntax newMemberAccess = memberAccess.WithName(SyntaxFactory.IdentifierName("UnwrapOr"));
        ArgumentListSyntax newArgs = SyntaxFactory.ArgumentList(
            SyntaxFactory.SingletonSeparatedList(
                SyntaxFactory.Argument(SyntaxFactory.LiteralExpression(SyntaxKind.DefaultLiteralExpression))));

        InvocationExpressionSyntax updated = invocation
            .WithExpression(newMemberAccess)
            .WithArgumentList(newArgs);

        return document.WithSyntaxRoot(root.ReplaceNode(invocation, updated));
    }

    private static async Task<Document> ConvertToStatefulDeferAsync(
        Document document,
        InvocationExpressionSyntax invocation,
        LambdaExpressionSyntax lambda,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        SemanticModel? semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || semanticModel is null)
        {
            return document;
        }

        DataFlowAnalysis? flow = semanticModel.AnalyzeDataFlow(lambda);
        if (flow is not { Succeeded: true } || flow.CapturedInside.Length != 1)
        {
            return document;
        }

        ISymbol captured = flow.CapturedInside[0];
        string capturedName = captured.Name;
        const string stateParam = "s";

        CSharpSyntaxNode rewrittenBody = (CSharpSyntaxNode)new IdentifierRewriter(capturedName, stateParam).Visit(lambda.Body);

        SimpleLambdaExpressionSyntax newLambda = SyntaxFactory.SimpleLambdaExpression(
                SyntaxFactory.Parameter(SyntaxFactory.Identifier(stateParam)).WithTrailingTrivia(SyntaxFactory.Space),
                rewrittenBody.WithLeadingTrivia(SyntaxFactory.Space))
            .WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.StaticKeyword).WithTrailingTrivia(SyntaxFactory.Space)))
            .WithArrowToken(SyntaxFactory.Token(SyntaxKind.EqualsGreaterThanToken));

        ArgumentListSyntax newArgs = SyntaxFactory.ArgumentList(
            SyntaxFactory.SeparatedList(
            [
                SyntaxFactory.Argument(SyntaxFactory.IdentifierName(capturedName)),
                SyntaxFactory.Argument(newLambda).WithLeadingTrivia(SyntaxFactory.Space),
            ]));

        InvocationExpressionSyntax updated = invocation.WithArgumentList(newArgs);
        return document.WithSyntaxRoot(root.ReplaceNode(invocation, updated));
    }

    private static async Task<Document> DiscardUnawaitedTaskAsync(
        Document document,
        ExpressionStatementSyntax statement,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        AssignmentExpressionSyntax discard = SyntaxFactory.AssignmentExpression(
            SyntaxKind.SimpleAssignmentExpression,
            SyntaxFactory.IdentifierName("_").WithTrailingTrivia(SyntaxFactory.Space),
            SyntaxFactory.Token(SyntaxKind.EqualsToken).WithTrailingTrivia(SyntaxFactory.Space),
            statement.Expression.WithoutLeadingTrivia());

        ExpressionStatementSyntax updated = statement
            .WithExpression(discard)
            .WithLeadingTrivia(statement.GetLeadingTrivia())
            .WithTrailingTrivia(statement.GetTrailingTrivia());

        return document.WithSyntaxRoot(root.ReplaceNode(statement, updated));
    }

    private static async Task<Document> AwaitUnawaitedTaskAsync(
        Document document,
        ExpressionStatementSyntax statement,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        AwaitExpressionSyntax awaitExpr = SyntaxFactory.AwaitExpression(
            SyntaxFactory.Token(SyntaxKind.AwaitKeyword).WithTrailingTrivia(SyntaxFactory.Space),
            statement.Expression.WithoutLeadingTrivia());

        ExpressionStatementSyntax updatedStmt = statement
            .WithExpression(awaitExpr)
            .WithLeadingTrivia(statement.GetLeadingTrivia())
            .WithTrailingTrivia(statement.GetTrailingTrivia());

        MethodDeclarationSyntax? method = statement.FirstAncestorOrSelf<MethodDeclarationSyntax>();
        if (method is not null && !method.Modifiers.Any(SyntaxKind.AsyncKeyword))
        {
            MethodDeclarationSyntax updatedMethod = method.ReplaceNode(statement, updatedStmt);
            SyntaxToken asyncToken = SyntaxFactory.Token(SyntaxKind.AsyncKeyword).WithTrailingTrivia(SyntaxFactory.Space);
            updatedMethod = updatedMethod.WithModifiers(updatedMethod.Modifiers.Add(asyncToken));
            if (updatedMethod.ReturnType is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword })
            {
                updatedMethod = updatedMethod.WithReturnType(
                    SyntaxFactory.ParseTypeName("Task").WithTriviaFrom(updatedMethod.ReturnType));
            }

            return document.WithSyntaxRoot(root.ReplaceNode(method, updatedMethod));
        }

        return document.WithSyntaxRoot(root.ReplaceNode(statement, updatedStmt));
    }

    private static async Task<Document> RenameInvocationAsync(
        Document document,
        InvocationExpressionSyntax invocation,
        string newMethodName,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return document;
        }

        InvocationExpressionSyntax updated = invocation.WithExpression(
            memberAccess.WithName(SyntaxFactory.IdentifierName(newMethodName)));

        return document.WithSyntaxRoot(root.ReplaceNode(invocation, updated));
    }

    private static async Task<Document> AddUsingKeywordAsync(
        Document document,
        LocalDeclarationStatementSyntax localDecl,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        LocalDeclarationStatementSyntax updated = localDecl
            .WithUsingKeyword(SyntaxFactory.Token(SyntaxKind.UsingKeyword)
                .WithLeadingTrivia(localDecl.GetLeadingTrivia())
                .WithTrailingTrivia(SyntaxFactory.Space))
            .WithDeclaration(localDecl.Declaration.WithoutLeadingTrivia());

        return document.WithSyntaxRoot(root.ReplaceNode(localDecl, updated));
    }

    private sealed class IdentifierRewriter(string oldName, string newName) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            if (node.Identifier.ValueText == oldName && node.Parent is not MemberAccessExpressionSyntax { Name: var name } || (node.Identifier.ValueText == oldName && node.Parent is MemberAccessExpressionSyntax m && m.Expression == node))
            {
                return node.WithIdentifier(SyntaxFactory.Identifier(newName).WithTriviaFrom(node.Identifier));
            }

            return base.VisitIdentifierName(node);
        }
    }
}
