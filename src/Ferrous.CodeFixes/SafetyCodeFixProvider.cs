using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.CodeFixes;

/// <summary>
/// Roslyn IDE quick-fix provider for Ferrous safety and concurrency rules
/// (<c>FE0407</c>, <c>FE0409</c>, <c>FE0414</c>, <c>FE0415</c>, <c>FE0417</c>, <c>FE0420</c>, <c>FE0501</c>).
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(SafetyCodeFixProvider))]
[Shared]
public sealed class SafetyCodeFixProvider : CodeFixProvider
{
    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds => [
        FerrousDiagnostics.AsyncVoid,
        FerrousDiagnostics.SyncOverAsync,
        FerrousDiagnostics.UncheckedArithmetic,
        FerrousDiagnostics.LossyNumericCast,
        FerrousDiagnostics.UndocumentedUnsafe,
        FerrousDiagnostics.UncheckedIndexing,
        FerrousDiagnostics.MutableStaticState,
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

        foreach (Diagnostic diagnostic in context.Diagnostics)
        {
            SyntaxNode node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
            RegisterForDiagnostic(context, root, node, diagnostic);
        }
    }

    private static void RegisterForDiagnostic(
        CodeFixContext context,
        SyntaxNode root,
        SyntaxNode node,
        Diagnostic diagnostic)
    {
        switch (diagnostic.Id)
        {
            case FerrousDiagnostics.AsyncVoid:
                RegisterAsyncVoidFix(context, root, node, diagnostic);
                break;
            case FerrousDiagnostics.SyncOverAsync:
                RegisterSyncOverAsyncFix(context, root, node, diagnostic);
                break;
            case FerrousDiagnostics.UncheckedArithmetic:
            case FerrousDiagnostics.LossyNumericCast:
                RegisterCheckedFix(context, root, node, diagnostic);
                break;
            case FerrousDiagnostics.UndocumentedUnsafe:
                RegisterSafetyCommentFix(context, root, node, diagnostic);
                break;
            case FerrousDiagnostics.UncheckedIndexing:
                RegisterSafeGetFix(context, root, node, diagnostic);
                break;
            case FerrousDiagnostics.MutableStaticState:
                RegisterMutexStaticFix(context, root, node, diagnostic);
                break;
        }
    }

    private static void RegisterAsyncVoidFix(CodeFixContext context, SyntaxNode root, SyntaxNode node, Diagnostic diagnostic)
    {
        MethodDeclarationSyntax? method = node.FirstAncestorOrSelf<MethodDeclarationSyntax>();
        if (method is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Change return type from 'void' to 'Task'",
                createChangedDocument: _ =>
                {
                    TypeSyntax taskType = SyntaxFactory.ParseTypeName("Task")
                        .WithTriviaFrom(method.ReturnType);
                    SyntaxNode newRoot = root.ReplaceNode(method, method.WithReturnType(taskType));
                    return Task.FromResult(context.Document.WithSyntaxRoot(newRoot));
                },
                equivalenceKey: "FE0407_AsyncTask"),
            diagnostic);
    }

    private static void RegisterSyncOverAsyncFix(CodeFixContext context, SyntaxNode root, SyntaxNode node, Diagnostic diagnostic)
    {
        ExpressionSyntax? expr = node.FirstAncestorOrSelf<InvocationExpressionSyntax>()
            ?? (ExpressionSyntax?)node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>();
        if (expr is null)
        {
            return;
        }

        AwaitExpressionSyntax? replacement = BuildAwaitReplacement(expr);
        if (replacement is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Replace blocking call with 'await'",
                createChangedDocument: _ =>
                {
                    SyntaxNode newRoot = root.ReplaceNode(expr, replacement.WithTriviaFrom(expr));
                    return Task.FromResult(context.Document.WithSyntaxRoot(newRoot));
                },
                equivalenceKey: "FE0409_Await"),
            diagnostic);
    }

    private static AwaitExpressionSyntax? BuildAwaitReplacement(ExpressionSyntax expr)
    {
        if (expr is MemberAccessExpressionSyntax { Name.Identifier.Text: "Result" } member)
        {
            return SyntaxFactory.AwaitExpression(member.Expression.WithoutTrivia());
        }

        if (expr is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } inv)
        {
            string name = ma.Name.Identifier.Text;
            if (name == "Wait")
            {
                return SyntaxFactory.AwaitExpression(ma.Expression.WithoutTrivia());
            }

            if (name == "GetResult"
                && ma.Expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax getAw }
                && getAw.Name.Identifier.Text == "GetAwaiter")
            {
                return SyntaxFactory.AwaitExpression(getAw.Expression.WithoutTrivia());
            }

            if (name == "Sleep")
            {
                InvocationExpressionSyntax delayCall = SyntaxFactory.InvocationExpression(
                    SyntaxFactory.ParseExpression("Task.Delay"),
                    inv.ArgumentList);
                return SyntaxFactory.AwaitExpression(delayCall);
            }
        }

        return null;
    }

    private static void RegisterCheckedFix(CodeFixContext context, SyntaxNode root, SyntaxNode node, Diagnostic diagnostic)
    {
        ExpressionSyntax? expr = node.FirstAncestorOrSelf<ExpressionSyntax>();
        if (expr is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Wrap in 'checked(...)'",
                createChangedDocument: _ =>
                {
                    CheckedExpressionSyntax checkedExpr = SyntaxFactory.CheckedExpression(
                        SyntaxKind.CheckedExpression,
                        expr.WithoutTrivia()).WithTriviaFrom(expr);
                    SyntaxNode newRoot = root.ReplaceNode(expr, checkedExpr);
                    return Task.FromResult(context.Document.WithSyntaxRoot(newRoot));
                },
                equivalenceKey: $"{diagnostic.Id}_Checked"),
            diagnostic);
    }

    private static void RegisterSafetyCommentFix(CodeFixContext context, SyntaxNode root, SyntaxNode node, Diagnostic diagnostic)
    {
        StatementSyntax? stmt = node.FirstAncestorOrSelf<StatementSyntax>();
        if (stmt is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Insert '// SAFETY:' invariant comment",
                createChangedDocument: _ =>
                {
                    SyntaxTriviaList leading = stmt.GetLeadingTrivia();
                    SyntaxTrivia indent = leading.LastOrDefault(static t => t.IsKind(SyntaxKind.WhitespaceTrivia));
                    SyntaxTrivia comment = SyntaxFactory.Comment("// SAFETY: TODO document safety invariant");
                    SyntaxTrivia newline = SyntaxFactory.EndOfLine("\n");
                    SyntaxTriviaList updatedLeading = leading.Add(comment).Add(newline);
                    if (indent.IsKind(SyntaxKind.WhitespaceTrivia))
                    {
                        updatedLeading = updatedLeading.Add(indent);
                    }

                    SyntaxNode newRoot = root.ReplaceNode(stmt, stmt.WithLeadingTrivia(updatedLeading));
                    return Task.FromResult(context.Document.WithSyntaxRoot(newRoot));
                },
                equivalenceKey: "FE0417_SafetyComment"),
            diagnostic);
    }

    private static void RegisterSafeGetFix(CodeFixContext context, SyntaxNode root, SyntaxNode node, Diagnostic diagnostic)
    {
        ElementAccessExpressionSyntax? elementAccess = node.FirstAncestorOrSelf<ElementAccessExpressionSyntax>();
        if (elementAccess is null || elementAccess.ArgumentList.Arguments.Count != 1)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Replace unchecked indexing with '.Get(...)'",
                createChangedDocument: _ =>
                {
                    InvocationExpressionSyntax getCall = SyntaxFactory.InvocationExpression(
                        SyntaxFactory.MemberAccessExpression(
                            SyntaxKind.SimpleMemberAccessExpression,
                            elementAccess.Expression.WithoutTrivia(),
                            SyntaxFactory.IdentifierName("Get")),
                        SyntaxFactory.ArgumentList(elementAccess.ArgumentList.Arguments))
                        .WithTriviaFrom(elementAccess);
                    SyntaxNode newRoot = root.ReplaceNode(elementAccess, getCall);
                    return Task.FromResult(context.Document.WithSyntaxRoot(newRoot));
                },
                equivalenceKey: "FE0420_SafeGet"),
            diagnostic);
    }

    private static void RegisterMutexStaticFix(CodeFixContext context, SyntaxNode root, SyntaxNode node, Diagnostic diagnostic)
    {
        FieldDeclarationSyntax? field = node.FirstAncestorOrSelf<FieldDeclarationSyntax>();
        if (field is null || field.Declaration.Variables.Count != 1)
        {
            return;
        }

        VariableDeclaratorSyntax variable = field.Declaration.Variables[0];
        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Wrap static field in 'Mutex<T>'",
                createChangedDocument: _ =>
                {
                    TypeSyntax innerType = field.Declaration.Type.WithoutTrivia();
                    TypeSyntax mutexType = SyntaxFactory.ParseTypeName($"Mutex<{innerType}>")
                        .WithTriviaFrom(field.Declaration.Type);

                    ExpressionSyntax initExpr = variable.Initializer?.Value.WithoutTrivia()
                        ?? SyntaxFactory.ParseExpression("default!");
                    EqualsValueClauseSyntax newInit = SyntaxFactory.EqualsValueClause(
                        SyntaxFactory.ParseExpression($"new({initExpr})"));

                    VariableDeclaratorSyntax newVar = variable.WithInitializer(newInit);
                    VariableDeclarationSyntax newDecl = field.Declaration
                        .WithType(mutexType)
                        .WithVariables(SyntaxFactory.SingletonSeparatedList(newVar));

                    SyntaxTokenList mods = field.Modifiers;
                    if (!mods.Any(SyntaxKind.ReadOnlyKeyword))
                    {
                        mods = mods.Add(SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword).WithTrailingTrivia(SyntaxFactory.Space));
                    }

                    FieldDeclarationSyntax newField = field.WithModifiers(mods).WithDeclaration(newDecl);
                    SyntaxNode newRoot = root.ReplaceNode(field, newField);
                    return Task.FromResult(context.Document.WithSyntaxRoot(newRoot));
                },
                equivalenceKey: "FE0501_WrapMutex"),
            diagnostic);
    }
}
