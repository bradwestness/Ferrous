using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.CodeFixes;

/// <summary>
/// Roslyn IDE quick-fix provider for extended Ferrous safety and immutability rules:
/// <list type="bullet">
///   <item><description><c>FE0405</c>: Generate a private <c>System.Threading.Lock</c> field for unsafe <c>lock</c> targets.</description></item>
///   <item><description><c>FE0406</c>: Replace null-forgiving <c>expr!</c> with <c>Option.FromNullable(expr)</c> or null-check throw.</description></item>
///   <item><description><c>FE0411</c>: Add <c>throw;</c> inside swallowed empty <c>catch</c> blocks.</description></item>
///   <item><description><c>FE0412</c>: Add <c>readonly</c> modifier to non-mutating struct members causing defensive copies.</description></item>
///   <item><description><c>FE0416</c>: Replace exact floating-point <c>==</c>/<c>!=</c> with epsilon tolerance comparisons.</description></item>
///   <item><description><c>FE0428</c>: Replace mutable collection properties on <c>record</c>/<c>[Immutable]</c> types with immutable collections.</description></item>
/// </list>
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(ExtendedSafetyCodeFixProvider))]
[Shared]
public sealed class ExtendedSafetyCodeFixProvider : CodeFixProvider
{
    /// <summary>Equivalence key for FE0405 private Lock field fix.</summary>
    public const string PrivateLockEquivalenceKey = "FE0405_PrivateLock";

    /// <summary>Equivalence key for FE0406 Option.FromNullable fix.</summary>
    public const string NullForgivingOptionEquivalenceKey = "FE0406_OptionFromNullable";

    /// <summary>Equivalence key for FE0406 ArgumentNullException.ThrowIfNull fix.</summary>
    public const string NullForgivingGuardEquivalenceKey = "FE0406_ThrowIfNull";

    /// <summary>Equivalence key for FE0411 rethrow fix.</summary>
    public const string SwallowedCatchRethrowEquivalenceKey = "FE0411_Rethrow";

    /// <summary>Equivalence key for FE0412 readonly member fix.</summary>
    public const string DefensiveCopyReadOnlyEquivalenceKey = "FE0412_AddReadOnly";

    /// <summary>Equivalence key for FE0416 float epsilon tolerance fix.</summary>
    public const string FloatEpsilonEquivalenceKey = "FE0416_FloatEpsilon";

    /// <summary>Equivalence key for FE0428 immutable collection property fix.</summary>
    public const string ImmutableCollectionEquivalenceKey = "FE0428_ImmutableCollection";

    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds => [
        FerrousDiagnostics.UnsafeLockTarget,
        FerrousDiagnostics.NullForgivingOperator,
        FerrousDiagnostics.EmptyCatchBlock,
        FerrousDiagnostics.DefensiveStructCopy,
        FerrousDiagnostics.FloatingPointEquality,
        FerrousDiagnostics.MutableCollectionProperty,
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
                case FerrousDiagnostics.UnsafeLockTarget:
                    RegisterPrivateLockFix(context, root, node, diagnostic);
                    break;
                case FerrousDiagnostics.NullForgivingOperator:
                    RegisterNullForgivingFixes(context, root, node, diagnostic);
                    break;
                case FerrousDiagnostics.EmptyCatchBlock:
                    RegisterSwallowedCatchFix(context, root, node, diagnostic);
                    break;
                case FerrousDiagnostics.DefensiveStructCopy:
                    RegisterDefensiveCopyFix(context, node, diagnostic);
                    break;
                case FerrousDiagnostics.FloatingPointEquality:
                    RegisterFloatEpsilonFix(context, node, diagnostic);
                    break;
                case FerrousDiagnostics.MutableCollectionProperty:
                    RegisterImmutableCollectionFix(context, root, node, diagnostic);
                    break;
            }
        }
    }

    private static void RegisterPrivateLockFix(CodeFixContext context, SyntaxNode root, SyntaxNode node, Diagnostic diagnostic)
    {
        LockStatementSyntax? lockStmt = node.FirstAncestorOrSelf<LockStatementSyntax>();
        TypeDeclarationSyntax? typeDecl = lockStmt?.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (lockStmt is null || typeDecl is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Use a private 'System.Threading.Lock' field",
                createChangedDocument: _ =>
                {
                    bool hasLockField = typeDecl.Members
                        .OfType<FieldDeclarationSyntax>()
                        .Any(static f => f.Declaration.Variables.Any(static v => v.Identifier.ValueText == "_lock"));

                    LockStatementSyntax updatedLock = lockStmt.WithExpression(
                        SyntaxFactory.IdentifierName("_lock").WithTriviaFrom(lockStmt.Expression));

                    TypeDeclarationSyntax updatedType = typeDecl.ReplaceNode(lockStmt, updatedLock);
                    if (!hasLockField)
                    {
                        MemberDeclarationSyntax lockField = SyntaxFactory.ParseMemberDeclaration(
                            "    private readonly System.Threading.Lock _lock = new();\n")!;
                        updatedType = updatedType.WithMembers(updatedType.Members.Insert(0, lockField));
                    }

                    return Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(typeDecl, updatedType)));
                },
                equivalenceKey: PrivateLockEquivalenceKey),
            diagnostic);
    }

    private static void RegisterNullForgivingFixes(CodeFixContext context, SyntaxNode root, SyntaxNode node, Diagnostic diagnostic)
    {
        PostfixUnaryExpressionSyntax? bang = node.FirstAncestorOrSelf<PostfixUnaryExpressionSyntax>();
        if (bang is null || !bang.IsKind(SyntaxKind.SuppressNullableWarningExpression))
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Wrap in 'Option.FromNullable(...)'",
                createChangedDocument: _ =>
                {
                    ExpressionSyntax optExpr = SyntaxFactory.ParseExpression($"Option.FromNullable({bang.Operand})")
                        .WithTriviaFrom(bang);
                    return Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(bang, optExpr)));
                },
                equivalenceKey: NullForgivingOptionEquivalenceKey),
            diagnostic);

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Replace with explicit null check ('?? throw new ArgumentNullException(...)')",
                createChangedDocument: _ =>
                {
                    string operandText = bang.Operand.ToString();
                    ExpressionSyntax guardExpr = SyntaxFactory.ParseExpression(
                        $"({operandText} ?? throw new System.ArgumentNullException(nameof({operandText})))")
                        .WithTriviaFrom(bang);
                    return Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(bang, guardExpr)));
                },
                equivalenceKey: NullForgivingGuardEquivalenceKey),
            diagnostic);
    }

    private static void RegisterSwallowedCatchFix(CodeFixContext context, SyntaxNode root, SyntaxNode node, Diagnostic diagnostic)
    {
        CatchClauseSyntax? catchClause = node.FirstAncestorOrSelf<CatchClauseSyntax>();
        if (catchClause is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Rethrow exception with 'throw;'",
                createChangedDocument: _ =>
                {
                    StatementSyntax rethrow = SyntaxFactory.ParseStatement("throw;\n");
                    BlockSyntax updatedBlock = catchClause.Block.AddStatements(rethrow);
                    return Task.FromResult(context.Document.WithSyntaxRoot(
                        root.ReplaceNode(catchClause, catchClause.WithBlock(updatedBlock))));
                },
                equivalenceKey: SwallowedCatchRethrowEquivalenceKey),
            diagnostic);
    }

    private static void RegisterDefensiveCopyFix(CodeFixContext context, SyntaxNode node, Diagnostic diagnostic)
    {
        ExpressionSyntax? access = node.FirstAncestorOrSelf<InvocationExpressionSyntax>()
            ?? (ExpressionSyntax?)node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>();
        if (access is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Add 'readonly' modifier to called struct member",
                createChangedDocument: ct => AddReadOnlyToStructMemberAsync(context.Document, access, ct),
                equivalenceKey: DefensiveCopyReadOnlyEquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> AddReadOnlyToStructMemberAsync(
        Document document,
        ExpressionSyntax access,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        SemanticModel? semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || semanticModel is null)
        {
            return document;
        }

        ISymbol? symbol = semanticModel.GetSymbolInfo(access, cancellationToken).Symbol;
        if (symbol is not IMethodSymbol { IsReadOnly: false } method || method.DeclaringSyntaxReferences.Length == 0)
        {
            return document;
        }

        SyntaxNode declNode = await method.DeclaringSyntaxReferences[0].GetSyntaxAsync(cancellationToken).ConfigureAwait(false);
        if (declNode is not MethodDeclarationSyntax methodDecl
            || methodDecl.SyntaxTree != root.SyntaxTree
            || methodDecl.Modifiers.Any(SyntaxKind.ReadOnlyKeyword))
        {
            return document;
        }

        SyntaxToken readOnlyToken = SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword).WithTrailingTrivia(SyntaxFactory.Space);
        MethodDeclarationSyntax updatedMethod = methodDecl.WithModifiers(methodDecl.Modifiers.Add(readOnlyToken));
        return document.WithSyntaxRoot(root.ReplaceNode(methodDecl, updatedMethod));
    }

    private static void RegisterFloatEpsilonFix(CodeFixContext context, SyntaxNode node, Diagnostic diagnostic)
    {
        BinaryExpressionSyntax? binary = node.FirstAncestorOrSelf<BinaryExpressionSyntax>();
        if (binary is null || !(binary.IsKind(SyntaxKind.EqualsExpression) || binary.IsKind(SyntaxKind.NotEqualsExpression)))
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: "Compare with epsilon tolerance",
                createChangedDocument: ct => ReplaceFloatComparisonAsync(context.Document, binary, ct),
                equivalenceKey: FloatEpsilonEquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> ReplaceFloatComparisonAsync(
        Document document,
        BinaryExpressionSyntax binary,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        SemanticModel? semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || semanticModel is null)
        {
            return document;
        }

        ITypeSymbol? leftType = semanticModel.GetTypeInfo(binary.Left, cancellationToken).Type;
        bool isSingle = leftType?.SpecialType == SpecialType.System_Single;
        string absCall = isSingle ? "System.MathF.Abs" : "System.Math.Abs";
        string epsilon = isSingle ? "1e-6f" : "1e-9";
        string op = binary.IsKind(SyntaxKind.EqualsExpression) ? "<=" : ">";

        ExpressionSyntax replacement = SyntaxFactory.ParseExpression(
            $"{absCall}({binary.Left} - {binary.Right}) {op} {epsilon}")
            .WithTriviaFrom(binary);

        return document.WithSyntaxRoot(root.ReplaceNode(binary, replacement));
    }

    private static void RegisterImmutableCollectionFix(CodeFixContext context, SyntaxNode root, SyntaxNode node, Diagnostic diagnostic)
    {
        TypeSyntax? typeSyntax = node.FirstAncestorOrSelf<PropertyDeclarationSyntax>()?.Type
            ?? node.FirstAncestorOrSelf<ParameterSyntax>()?.Type;
        if (typeSyntax is null)
        {
            return;
        }

        TypeSyntax? replacement = MapToImmutableType(typeSyntax);
        if (replacement is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: $"Change type to '{replacement}'",
                createChangedDocument: _ => Task.FromResult(
                    context.Document.WithSyntaxRoot(root.ReplaceNode(typeSyntax, replacement.WithTriviaFrom(typeSyntax)))),
                equivalenceKey: ImmutableCollectionEquivalenceKey),
            diagnostic);
    }

    private static TypeSyntax? MapToImmutableType(TypeSyntax typeSyntax)
    {
        if (typeSyntax is ArrayTypeSyntax arrayType)
        {
            return SyntaxFactory.ParseTypeName($"ImmutableArray<{arrayType.ElementType}>");
        }

        if (typeSyntax is GenericNameSyntax generic)
        {
            string name = generic.Identifier.ValueText;
            SeparatedSyntaxList<TypeSyntax> args = generic.TypeArgumentList.Arguments;
            if (name is "List" or "IList" or "ICollection" or "Collection" or "ObservableCollection" && args.Count == 1)
            {
                return SyntaxFactory.ParseTypeName($"ImmutableArray<{args[0]}>");
            }

            if (name is "Dictionary" or "IDictionary" or "SortedDictionary" or "SortedList" && args.Count == 2)
            {
                return SyntaxFactory.ParseTypeName($"ImmutableDictionary<{args[0]}, {args[1]}>");
            }

            if (name is "HashSet" or "ISet" or "SortedSet" && args.Count == 1)
            {
                return SyntaxFactory.ParseTypeName($"ImmutableHashSet<{args[0]}>");
            }
        }

        return null;
    }
}
