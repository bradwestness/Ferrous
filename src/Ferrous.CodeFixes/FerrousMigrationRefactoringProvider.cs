using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.CodeFixes;

/// <summary>
/// On-demand Roslyn IDE refactoring provider (<c>Ctrl+.</c> / lightbulb) for progressively migrating
/// idiomatic C# code to Ferrous:
/// <list type="bullet">
///   <item>Convert throwing method (sync or <c>async Task&lt;T&gt;</c>/<c>ValueTask&lt;T&gt;</c>) to <c>Result&lt;T, string&gt;</c></item>
///   <item>Convert nullable-returning method (<c>T?</c>, <c>Task&lt;T?&gt;</c>, or expression-bodied) to <c>Option&lt;T&gt;</c></item>
///   <item>Wrap primitive parameter in a <c>[Newtype(typeof(T))]</c> struct</item>
/// </list>
/// </summary>
[ExportCodeRefactoringProvider(LanguageNames.CSharp, Name = nameof(FerrousMigrationRefactoringProvider))]
[Shared]
public sealed class FerrousMigrationRefactoringProvider : CodeRefactoringProvider
{
    private static readonly HashSet<string> PrimitiveTypeNames = new(StringComparer.Ordinal)
    {
        "int", "long", "short", "byte", "uint", "ulong", "decimal", "double", "float", "string", "Guid",
        "Int32", "Int64", "Int16", "Byte", "Decimal", "Double", "Single", "String",
    };

    /// <inheritdoc />
    public override async Task ComputeRefactoringsAsync(CodeRefactoringContext context)
    {
        SyntaxNode? root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return;
        }

        SyntaxNode node = root.FindNode(context.Span, getInnermostNodeForTie: true);

        ParameterSyntax? parameter = node.FirstAncestorOrSelf<ParameterSyntax>();
        if (parameter is not null && CanWrapInNewtype(parameter))
        {
            string newtypeName = ToPascalCase(parameter.Identifier.ValueText);
            context.RegisterRefactoring(
                CodeAction.Create(
                    title: $"Ferrous: Wrap parameter '{parameter.Identifier.ValueText}' in [Newtype] '{newtypeName}'",
                    createChangedDocument: _ => Task.FromResult(ApplyWrapParameterInNewtype(context.Document, root, parameter, newtypeName)),
                    equivalenceKey: "Ferrous.Migrate.WrapNewtype"));
        }

        MethodDeclarationSyntax? method = node.FirstAncestorOrSelf<MethodDeclarationSyntax>();
        if (method is null)
        {
            return;
        }

        if (TryUnwrapNullableReturn(method, out _, out _))
        {
            context.RegisterRefactoring(
                CodeAction.Create(
                    title: $"Ferrous: Convert '{method.Identifier.ValueText}' return type to Option<T>",
                    createChangedDocument: _ => Task.FromResult(ApplyNullableToOption(context.Document, root, method)),
                    equivalenceKey: "Ferrous.Migrate.NullableToOption"));
        }

        if (CanConvertThrowingToResult(method))
        {
            context.RegisterRefactoring(
                CodeAction.Create(
                    title: $"Ferrous: Convert throwing method '{method.Identifier.ValueText}' to Result<T, string>",
                    createChangedDocument: _ => Task.FromResult(ApplyThrowingToResult(context.Document, root, method)),
                    equivalenceKey: "Ferrous.Migrate.ThrowingToResult"));
        }
    }

    private static bool TryUnwrapNullableReturn(
        MethodDeclarationSyntax method,
        out string? asyncWrapper,
        out string innerType)
    {
        if (method.ReturnType is NullableTypeSyntax directNullable)
        {
            asyncWrapper = null;
            innerType = directNullable.ElementType.ToString();
            return true;
        }

        if (method.Modifiers.Any(SyntaxKind.AsyncKeyword)
            && TryGetAsyncGenericReturn(method.ReturnType, out string? wrapper, out TypeSyntax? arg)
            && arg is NullableTypeSyntax asyncNullable)
        {
            asyncWrapper = wrapper;
            innerType = asyncNullable.ElementType.ToString();
            return true;
        }

        asyncWrapper = null;
        innerType = string.Empty;
        return false;
    }

    private static bool TryGetAsyncGenericReturn(TypeSyntax returnType, out string? wrapperName, out TypeSyntax? innerArg)
    {
        if (returnType is GenericNameSyntax generic
            && generic.TypeArgumentList.Arguments.Count == 1
            && generic.Identifier.ValueText is "Task" or "ValueTask")
        {
            wrapperName = generic.Identifier.ValueText;
            innerArg = generic.TypeArgumentList.Arguments[0];
            return true;
        }

        wrapperName = null;
        innerArg = null;
        return false;
    }

    private static bool CanConvertThrowingToResult(MethodDeclarationSyntax method)
    {
        if (method.Body is null)
        {
            return false;
        }

        if (method.ReturnType is PredefinedTypeSyntax predefined && predefined.Keyword.IsKind(SyntaxKind.VoidKeyword))
        {
            return false;
        }

        string returnText = method.ReturnType.ToString();
        if (returnText is "Task" or "ValueTask"
            || returnText.StartsWith("Result<", StringComparison.Ordinal)
            || returnText.StartsWith("Task<Result<", StringComparison.Ordinal)
            || returnText.StartsWith("ValueTask<Result<", StringComparison.Ordinal))
        {
            return false;
        }

        return EnumerateOwnedStatements(method.Body).OfType<ThrowStatementSyntax>().Any();
    }

    private static bool CanWrapInNewtype(ParameterSyntax parameter)
    {
        if (parameter.Type is null || string.IsNullOrWhiteSpace(parameter.Identifier.ValueText))
        {
            return false;
        }

        return PrimitiveTypeNames.Contains(parameter.Type.ToString().Trim());
    }

    private static Document ApplyNullableToOption(Document document, SyntaxNode root, MethodDeclarationSyntax method)
    {
        TryUnwrapNullableReturn(method, out string? asyncWrapper, out string innerType);
        string newReturnName = asyncWrapper is not null
            ? $"{asyncWrapper}<Option<{innerType}>>"
            : $"Option<{innerType}>";

        TypeSyntax optionType = SyntaxFactory.ParseTypeName(newReturnName).WithTriviaFrom(method.ReturnType);
        MethodDeclarationSyntax updated = method.WithReturnType(optionType);

        if (updated.Body is not null)
        {
            var rewriter = new NullableReturnRewriter(innerType);
            var newBody = (BlockSyntax)rewriter.Visit(updated.Body);
            updated = updated.WithBody(newBody);
        }
        else if (updated.ExpressionBody is not null)
        {
            ExpressionSyntax expr = updated.ExpressionBody.Expression;
            ExpressionSyntax wrapped = expr.IsKind(SyntaxKind.NullLiteralExpression)
                ? SyntaxFactory.ParseExpression($"Option.None<{innerType}>()")
                : SyntaxFactory.ParseExpression($"Option.FromNullable({expr})");
            updated = updated.WithExpressionBody(
                updated.ExpressionBody.WithExpression(wrapped.WithTriviaFrom(expr)));
        }

        SyntaxNode newRoot = EnsureUsing(root.ReplaceNode(method, updated), "Ferrous.Results");
        return document.WithSyntaxRoot(newRoot);
    }

    private static Document ApplyThrowingToResult(Document document, SyntaxNode root, MethodDeclarationSyntax method)
    {
        string? asyncWrapper = null;
        TypeSyntax? innerArg = null;
        bool isAsyncGeneric = method.Modifiers.Any(SyntaxKind.AsyncKeyword)
            && TryGetAsyncGenericReturn(method.ReturnType, out asyncWrapper, out innerArg);

        string innerType = isAsyncGeneric && innerArg is not null
            ? innerArg.ToString()
            : method.ReturnType.ToString();

        string newReturnName = isAsyncGeneric && asyncWrapper is not null
            ? $"{asyncWrapper}<Result<{innerType}, string>>"
            : $"Result<{innerType}, string>";

        TypeSyntax resultType = SyntaxFactory.ParseTypeName(newReturnName).WithTriviaFrom(method.ReturnType);

        var rewriter = new ThrowingMethodRewriter(innerType);
        var newBody = (BlockSyntax)rewriter.Visit(method.Body!);
        MethodDeclarationSyntax updated = method.WithReturnType(resultType).WithBody(newBody);

        SyntaxNode newRoot = EnsureUsing(root.ReplaceNode(method, updated), "Ferrous.Results");
        return document.WithSyntaxRoot(newRoot);
    }

    private static Document ApplyWrapParameterInNewtype(
        Document document,
        SyntaxNode root,
        ParameterSyntax parameter,
        string newtypeName)
    {
        string underlyingType = parameter.Type!.ToString().Trim();
        ParameterSyntax updatedParam = parameter.WithType(
            SyntaxFactory.ParseTypeName(newtypeName).WithTriviaFrom(parameter.Type));

        SyntaxNode updatedRoot = root.ReplaceNode(parameter, updatedParam);

        bool alreadyExists = updatedRoot.DescendantNodes()
            .OfType<StructDeclarationSyntax>()
            .Any(s => string.Equals(s.Identifier.ValueText, newtypeName, StringComparison.Ordinal));

        if (!alreadyExists)
        {
            MemberDeclarationSyntax newtypeDecl = SyntaxFactory.ParseMemberDeclaration(
                $"[Newtype(typeof({underlyingType}))]\npublic readonly partial struct {newtypeName};\n\n")!;

            TypeDeclarationSyntax? enclosingType = updatedRoot.DescendantNodes()
                .OfType<TypeDeclarationSyntax>()
                .FirstOrDefault(t => t.DescendantNodes().OfType<ParameterSyntax>()
                    .Any(p => p.Identifier.ValueText == parameter.Identifier.ValueText
                        && p.Type?.ToString().Trim() == newtypeName));

            if (enclosingType?.Parent is BaseNamespaceDeclarationSyntax ns)
            {
                int idx = ns.Members.IndexOf(enclosingType);
                updatedRoot = updatedRoot.ReplaceNode(ns, ns.WithMembers(ns.Members.Insert(idx, newtypeDecl)));
            }
            else if (updatedRoot is CompilationUnitSyntax cu)
            {
                updatedRoot = cu.WithMembers(cu.Members.Insert(0, newtypeDecl));
            }
        }

        updatedRoot = EnsureUsing(updatedRoot, "Ferrous");
        return document.WithSyntaxRoot(updatedRoot);
    }

    private static SyntaxNode EnsureUsing(SyntaxNode root, string namespaceName)
    {
        if (root is not CompilationUnitSyntax cu)
        {
            return root;
        }

        if (cu.Usings.Any(u => string.Equals(u.Name?.ToString(), namespaceName, StringComparison.Ordinal)))
        {
            return root;
        }

        UsingDirectiveSyntax directive = SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(namespaceName))
            .WithTrailingTrivia(SyntaxFactory.LineFeed);
        return cu.AddUsings(directive);
    }

    private static IEnumerable<StatementSyntax> EnumerateOwnedStatements(SyntaxNode root)
    {
        foreach (SyntaxNode child in root.ChildNodes())
        {
            if (child is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)
            {
                continue;
            }

            if (child is StatementSyntax stmt)
            {
                yield return stmt;
            }

            foreach (StatementSyntax nested in EnumerateOwnedStatements(child))
            {
                yield return nested;
            }
        }
    }

    private static string ToPascalCase(string identifier)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return "WrappedValue";
        }

        return char.ToUpperInvariant(identifier[0]) + identifier.Substring(1);
    }

    private sealed class NullableReturnRewriter(string innerType) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;

        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;

        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;

        public override SyntaxNode? VisitReturnStatement(ReturnStatementSyntax node)
        {
            if (node.Expression is null)
            {
                return node;
            }

            ExpressionSyntax replacement = node.Expression.IsKind(SyntaxKind.NullLiteralExpression)
                ? SyntaxFactory.ParseExpression($"Option.None<{innerType}>()")
                : SyntaxFactory.ParseExpression($"Option.Some({node.Expression})");

            return node.WithExpression(replacement.WithTriviaFrom(node.Expression));
        }
    }

    private sealed class ThrowingMethodRewriter(string innerType) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;

        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;

        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;

        public override SyntaxNode? VisitReturnStatement(ReturnStatementSyntax node)
        {
            if (node.Expression is null)
            {
                return node;
            }

            ExpressionSyntax wrapped = SyntaxFactory.ParseExpression($"Result.Ok<{innerType}, string>({node.Expression})")
                .WithTriviaFrom(node.Expression);
            return node.WithExpression(wrapped);
        }

        public override SyntaxNode? VisitThrowStatement(ThrowStatementSyntax node)
        {
            string messageExpr = ExtractErrorMessage(node.Expression);
            StatementSyntax replacement = SyntaxFactory.ParseStatement($"return Result.Err<{innerType}, string>({messageExpr});")
                .WithTriviaFrom(node);
            return replacement;
        }

        private static string ExtractErrorMessage(ExpressionSyntax? thrown)
        {
            if (thrown is ObjectCreationExpressionSyntax creation
                && creation.ArgumentList?.Arguments.Count > 0)
            {
                ExpressionSyntax firstArg = creation.ArgumentList.Arguments[0].Expression;
                return firstArg.ToString();
            }

            return "\"Operation failed.\"";
        }
    }
}
