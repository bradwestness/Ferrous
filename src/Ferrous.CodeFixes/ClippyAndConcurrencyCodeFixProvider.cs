using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.CodeFixes;

/// <summary>
/// Roslyn IDE quick-fix provider for Clippy-parity and structured-concurrency diagnostics:
/// <list type="bullet">
///   <item><description><c>FE0425</c>: Remove needless <c>.ToList()</c>/<c>.ToArray()</c> or rewrite <c>.Count() &gt; 0</c> to <c>.Any()</c>.</description></item>
///   <item><description><c>FE0427</c>: Rewrite <c>if (x.IsOk / IsSome / IsErr)</c> + <c>.Unwrap()</c>/<c>.UnwrapErr()</c> to <c>TryGetOk</c>/<c>TryGetValue</c>/<c>TryGetErr</c>.</description></item>
///   <item><description><c>FE0503</c>: Rewrite detached <c>Task.Run(...)</c> inside a <c>TaskScope</c> to <c>scope.Spawn(...)</c>.</description></item>
/// </list>
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(ClippyAndConcurrencyCodeFixProvider))]
[Shared]
public sealed class ClippyAndConcurrencyCodeFixProvider : CodeFixProvider
{
    /// <summary>Equivalence key for removing needless collection materialization.</summary>
    public const string NeedlessCollectEquivalenceKey = "FE0425_RemoveNeedlessCollect";

    /// <summary>Equivalence key for rewriting guarded Unwrap to TryGet*.</summary>
    public const string GuardedUnwrapEquivalenceKey = "FE0427_TryGetPattern";

    /// <summary>Equivalence key for rewriting detached Task.Run to TaskScope.Spawn.</summary>
    public const string TaskScopeSpawnEquivalenceKey = "FE0503_UseTaskScopeSpawn";

    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds => [
        FerrousDiagnostics.NeedlessCollectionAllocation,
        FerrousDiagnostics.UnnecessaryUnwrap,
        FerrousDiagnostics.DetachedTaskInScope,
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
            switch (diagnostic.Id)
            {
                case FerrousDiagnostics.NeedlessCollectionAllocation:
                    RegisterNeedlessCollectFix(context, root, node, diagnostic);
                    break;
                case FerrousDiagnostics.UnnecessaryUnwrap:
                    RegisterGuardedUnwrapFix(context, node, diagnostic);
                    break;
                case FerrousDiagnostics.DetachedTaskInScope:
                    RegisterTaskScopeSpawnFix(context, node, diagnostic);
                    break;
            }
        }
    }

    private static void RegisterNeedlessCollectFix(
        CodeFixContext context,
        SyntaxNode root,
        SyntaxNode node,
        Diagnostic diagnostic)
    {
        // Case 1: expr.Count() > 0 -> expr.Any()
        BinaryExpressionSyntax? binary = node.FirstAncestorOrSelf<BinaryExpressionSyntax>();
        if (binary is { RawKind: (int)SyntaxKind.GreaterThanExpression }
            && binary.Left is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax countAccess } countInv
            && countAccess.Name.Identifier.ValueText == "Count"
            && countInv.ArgumentList.Arguments.Count == 0)
        {
            context.RegisterCodeFix(
                CodeAction.Create(
                    title: "Replace '.Count() > 0' with '.Any()'",
                    createChangedDocument: _ =>
                    {
                        InvocationExpressionSyntax anyCall = SyntaxFactory.InvocationExpression(
                            countAccess.WithName(SyntaxFactory.IdentifierName("Any")),
                            SyntaxFactory.ArgumentList()).WithTriviaFrom(binary);
                        return Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(binary, anyCall)));
                    },
                    equivalenceKey: NeedlessCollectEquivalenceKey),
                diagnostic);
            return;
        }

        // Case 2: expr.ToList().Any(...) / expr.ToArray().Count(...) -> expr.Any(...) / expr.Count(...)
        InvocationExpressionSyntax? outerInv = node.FirstAncestorOrSelf<InvocationExpressionSyntax>();
        if (outerInv is { Expression: MemberAccessExpressionSyntax outerAccess }
            && outerAccess.Name.Identifier.ValueText is "Any" or "Count"
            && outerAccess.Expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax innerAccess }
            && innerAccess.Name.Identifier.ValueText is "ToList" or "ToArray")
        {
            context.RegisterCodeFix(
                CodeAction.Create(
                    title: $"Remove needless '.{innerAccess.Name.Identifier.ValueText}()'",
                    createChangedDocument: _ =>
                    {
                        InvocationExpressionSyntax updated = outerInv.WithExpression(
                            outerAccess.WithExpression(innerAccess.Expression)).WithTriviaFrom(outerInv);
                        return Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(outerInv, updated)));
                    },
                    equivalenceKey: NeedlessCollectEquivalenceKey),
                diagnostic);
            return;
        }

        // Case 3: expr.ToList().Count / expr.ToArray().Length -> expr.Count()
        MemberAccessExpressionSyntax? propAccess = node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>();
        if (propAccess is not null
            && propAccess.Name.Identifier.ValueText is "Count" or "Length"
            && propAccess.Expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax matAccess }
            && matAccess.Name.Identifier.ValueText is "ToList" or "ToArray")
        {
            context.RegisterCodeFix(
                CodeAction.Create(
                    title: "Replace with '.Count()'",
                    createChangedDocument: _ =>
                    {
                        InvocationExpressionSyntax countCall = SyntaxFactory.InvocationExpression(
                            SyntaxFactory.MemberAccessExpression(
                                SyntaxKind.SimpleMemberAccessExpression,
                                matAccess.Expression,
                                SyntaxFactory.IdentifierName("Count")),
                            SyntaxFactory.ArgumentList()).WithTriviaFrom(propAccess);
                        return Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(propAccess, countCall)));
                    },
                    equivalenceKey: NeedlessCollectEquivalenceKey),
                diagnostic);
        }
    }

    private static void RegisterGuardedUnwrapFix(
        CodeFixContext context,
        SyntaxNode node,
        Diagnostic diagnostic)
    {
        InvocationExpressionSyntax? unwrapInv = node.FirstAncestorOrSelf<InvocationExpressionSyntax>();
        IfStatementSyntax? ifStmt = node.FirstAncestorOrSelf<IfStatementSyntax>();
        if (unwrapInv?.Expression is not MemberAccessExpressionSyntax unwrapAccess
            || ifStmt?.Condition is not MemberAccessExpressionSyntax condAccess)
        {
            return;
        }

        string guardProp = condAccess.Name.Identifier.ValueText;
        string unwrapMethod = unwrapAccess.Name.Identifier.ValueText;
        if (guardProp is not ("IsOk" or "IsSome" or "IsErr"))
        {
            return;
        }

        string targetText = condAccess.Expression.ToString();
        if (unwrapAccess.Expression.ToString() != targetText)
        {
            return;
        }

        string tryMethod = guardProp switch
        {
            "IsOk" => "TryGetOk",
            "IsSome" => "TryGetValue",
            _ => "TryGetErr",
        };
        string outVar = guardProp == "IsErr" ? "error" : "value";

        context.RegisterCodeFix(
            CodeAction.Create(
                title: $"Use '{tryMethod}(out var {outVar})' instead of '{unwrapMethod}()'",
                createChangedDocument: ct => RewriteGuardedUnwrapAsync(
                    context.Document, ifStmt, targetText, tryMethod, unwrapMethod, outVar, ct),
                equivalenceKey: GuardedUnwrapEquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> RewriteGuardedUnwrapAsync(
        Document document,
        IfStatementSyntax ifStmt,
        string targetText,
        string tryMethod,
        string unwrapMethod,
        string outVar,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        ExpressionSyntax newCondition = SyntaxFactory.ParseExpression($"{targetText}.{tryMethod}(out var {outVar})")
            .WithTriviaFrom(ifStmt.Condition);

        StatementSyntax newBody = (StatementSyntax)new UnwrapCallRewriter(targetText, unwrapMethod, outVar)
            .Visit(ifStmt.Statement);

        IfStatementSyntax updatedIf = ifStmt
            .WithCondition(newCondition)
            .WithStatement(newBody);

        return document.WithSyntaxRoot(root.ReplaceNode(ifStmt, updatedIf));
    }

    private static void RegisterTaskScopeSpawnFix(
        CodeFixContext context,
        SyntaxNode node,
        Diagnostic diagnostic)
    {
        InvocationExpressionSyntax? invocation = node.FirstAncestorOrSelf<InvocationExpressionSyntax>();
        if (invocation?.Expression is not MemberAccessExpressionSyntax)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Use TaskScope.Spawn(...) instead of Task.Run(...)",
                createChangedDocument: ct => ReplaceTaskRunWithSpawnAsync(context.Document, invocation, diagnostic, ct),
                equivalenceKey: TaskScopeSpawnEquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> ReplaceTaskRunWithSpawnAsync(
        Document document,
        InvocationExpressionSyntax invocation,
        Diagnostic diagnostic,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        SemanticModel? semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        string scopeName = FindScopeName(invocation, semanticModel, diagnostic, cancellationToken) ?? "scope";
        MemberAccessExpressionSyntax spawnAccess = SyntaxFactory.MemberAccessExpression(
            SyntaxKind.SimpleMemberAccessExpression,
            SyntaxFactory.IdentifierName(scopeName),
            SyntaxFactory.IdentifierName("Spawn")).WithTriviaFrom(invocation.Expression);

        ArgumentListSyntax updatedArgs = AdaptTaskRunArgumentsForSpawn(invocation.ArgumentList, semanticModel, cancellationToken);
        InvocationExpressionSyntax updated = invocation
            .WithExpression(spawnAccess)
            .WithArgumentList(updatedArgs);
        return document.WithSyntaxRoot(root.ReplaceNode(invocation, updated));
    }

    private static ArgumentListSyntax AdaptTaskRunArgumentsForSpawn(
        ArgumentListSyntax originalArgs,
        SemanticModel? semanticModel,
        CancellationToken cancellationToken)
    {
        if (originalArgs.Arguments.Count == 0)
        {
            return originalArgs;
        }

        ExpressionSyntax firstExpr = originalArgs.Arguments[0].Expression;
        if (firstExpr is not ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 0 } lambda)
        {
            return originalArgs;
        }

        ParameterListSyntax ctParamList = SyntaxFactory.ParameterList(
            SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Parameter(SyntaxFactory.Identifier("_"))));

        ExpressionSyntax adaptedLambda;
        if (lambda.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword))
        {
            adaptedLambda = lambda.WithParameterList(ctParamList);
        }
        else if (lambda.ExpressionBody is { } exprBody)
        {
            ITypeSymbol? bodyType = semanticModel?.GetTypeInfo(exprBody, cancellationToken).Type;
            bool isTask = bodyType?.OriginalDefinition?.ToDisplayString()
                is "System.Threading.Tasks.Task" or "System.Threading.Tasks.Task<TResult>";
            bool isVoid = bodyType?.SpecialType == SpecialType.System_Void;

            if (isTask)
            {
                adaptedLambda = lambda.WithParameterList(ctParamList);
            }
            else if (isVoid)
            {
                adaptedLambda = SyntaxFactory.ParseExpression($"_ => {{ {exprBody}; return System.Threading.Tasks.Task.CompletedTask; }}");
            }
            else
            {
                adaptedLambda = SyntaxFactory.ParseExpression($"_ => System.Threading.Tasks.Task.FromResult({exprBody})");
            }
        }
        else if (lambda.Block is { } block)
        {
            BlockSyntax withReturn = block.AddStatements(
                SyntaxFactory.ParseStatement("return System.Threading.Tasks.Task.CompletedTask;"));
            adaptedLambda = lambda.WithParameterList(ctParamList).WithBlock(withReturn);
        }
        else
        {
            adaptedLambda = lambda.WithParameterList(ctParamList);
        }

        return SyntaxFactory.ArgumentList(
            SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(adaptedLambda.WithTriviaFrom(firstExpr))));
    }

    private static string? FindScopeName(
        InvocationExpressionSyntax invocation,
        SemanticModel? semanticModel,
        Diagnostic diagnostic,
        CancellationToken cancellationToken)
    {
        if (semanticModel is not null)
        {
            foreach (ISymbol symbol in semanticModel.LookupSymbols(invocation.SpanStart))
            {
                ITypeSymbol? type = symbol switch
                {
                    ILocalSymbol local => local.Type,
                    IParameterSymbol param => param.Type,
                    _ => null,
                };
                if (type?.ToDisplayString() == "Ferrous.Concurrency.TaskScope")
                {
                    return symbol.Name;
                }
            }
        }

        // Fallback: parse active scope name from diagnostic message "active TaskScope '<name>'"
        string msg = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        const string marker = "active TaskScope '";
        int idx = msg.IndexOf(marker, StringComparison.Ordinal);
        if (idx >= 0)
        {
            int start = idx + marker.Length;
            int end = msg.IndexOf('\'', start);
            if (end > start)
            {
                return msg.Substring(start, end - start);
            }
        }

        return null;
    }

    private sealed class UnwrapCallRewriter(string targetText, string unwrapMethod, string replacementVar) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            if (node.Expression is MemberAccessExpressionSyntax ma
                && ma.Name.Identifier.ValueText == unwrapMethod
                && ma.Expression.ToString() == targetText
                && node.ArgumentList.Arguments.Count == 0)
            {
                return SyntaxFactory.IdentifierName(replacementVar).WithTriviaFrom(node);
            }

            return base.VisitInvocationExpression(node);
        }
    }
}
