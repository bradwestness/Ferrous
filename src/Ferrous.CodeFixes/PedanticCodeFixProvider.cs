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

    /// <summary>Equivalence key for converting capturing ScopeGuard.Defer to stateful static lambda.</summary>
    public const string StatefulDeferEquivalenceKey = "Ferrous.ConvertToStatefulDefer";

    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds => [
        PedanticAnalyzer.ExhaustiveEnumDiagnosticId,
        PedanticAnalyzer.UnwrapUsedDiagnosticId,
        PedanticAnalyzer.CapturingScopeGuardClosureDiagnosticId,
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
                        createChangedDocument: ct => AddMissingSwitchArmsAsync(context.Document, switchExpr, ct),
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
    }

    private static async Task<Document> AddMissingSwitchArmsAsync(
        Document document,
        SwitchExpressionSyntax switchExpr,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        SemanticModel? semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || semanticModel is null)
        {
            return document;
        }

        ITypeSymbol? targetType = semanticModel.GetTypeInfo(switchExpr.GoverningExpression, cancellationToken).Type;
        if (targetType is not INamedTypeSymbol enumType || enumType.TypeKind != TypeKind.Enum)
        {
            return document;
        }

        var existingNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (SwitchExpressionArmSyntax arm in switchExpr.Arms)
        {
            if (arm.Pattern is ConstantPatternSyntax { Expression: MemberAccessExpressionSyntax memberAccess })
            {
                existingNames.Add(memberAccess.Name.Identifier.ValueText);
            }
        }

        var newArms = new List<SwitchExpressionArmSyntax>(switchExpr.Arms);
        foreach (ISymbol member in enumType.GetMembers())
        {
            if (member is IFieldSymbol field && field.HasConstantValue && !existingNames.Contains(field.Name))
            {
                MemberAccessExpressionSyntax patternExpr = SyntaxFactory.MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    SyntaxFactory.IdentifierName(enumType.Name),
                    SyntaxFactory.IdentifierName(field.Name));

                ThrowExpressionSyntax throwExpr = SyntaxFactory.ThrowExpression(
                    SyntaxFactory.ObjectCreationExpression(SyntaxFactory.ParseTypeName("System.NotImplementedException"))
                        .WithArgumentList(SyntaxFactory.ArgumentList()));

                SwitchExpressionArmSyntax arm = SyntaxFactory.SwitchExpressionArm(
                    SyntaxFactory.ConstantPattern(patternExpr),
                    throwExpr);

                newArms.Add(arm);
            }
        }

        SwitchExpressionSyntax updated = switchExpr.WithArms(SyntaxFactory.SeparatedList(newArms));
        return document.WithSyntaxRoot(root.ReplaceNode(switchExpr, updated));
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
