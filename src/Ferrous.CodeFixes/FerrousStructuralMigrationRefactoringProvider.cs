using System.Composition;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.CodeFixes;

/// <summary>
/// On-demand Roslyn IDE structural refactoring provider (<c>Ctrl+.</c> / lightbulb) for migrating
/// higher-level C# patterns to Ferrous:
/// <list type="bullet">
///   <item>Convert <c>abstract record</c> hierarchy → <c>[DiscriminatedUnion]</c> struct</item>
///   <item>Convert <c>lock (_gate)</c> + protected field → <c>Mutex&lt;T&gt;</c></item>
/// </list>
/// </summary>
[ExportCodeRefactoringProvider(LanguageNames.CSharp, Name = nameof(FerrousStructuralMigrationRefactoringProvider))]
[Shared]
public sealed class FerrousStructuralMigrationRefactoringProvider : CodeRefactoringProvider
{
    /// <inheritdoc />
    public override async Task ComputeRefactoringsAsync(CodeRefactoringContext context)
    {
        SyntaxNode? root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return;
        }

        SyntaxNode node = root.FindNode(context.Span, getInnermostNodeForTie: true);

        RecordDeclarationSyntax? recordDecl = node.FirstAncestorOrSelf<RecordDeclarationSyntax>();
        if (recordDecl is not null && TryFindRecordHierarchy(root, recordDecl, out List<RecordDeclarationSyntax> cases))
        {
            context.RegisterRefactoring(
                CodeAction.Create(
                    title: $"Ferrous: Convert '{recordDecl.Identifier.ValueText}' record hierarchy to [DiscriminatedUnion]",
                    createChangedDocument: _ => Task.FromResult(ApplyRecordHierarchyToUnion(context.Document, root, recordDecl, cases)),
                    equivalenceKey: "Ferrous.Migrate.RecordHierarchyToUnion"));
        }

        LockStatementSyntax? lockStmt = node.FirstAncestorOrSelf<LockStatementSyntax>();
        if (lockStmt is not null && TryFindLockTarget(lockStmt, out TypeDeclarationSyntax? owner, out FieldDeclarationSyntax? gateField, out FieldDeclarationSyntax? dataField))
        {
            string fieldName = dataField!.Declaration.Variables[0].Identifier.ValueText;
            context.RegisterRefactoring(
                CodeAction.Create(
                    title: $"Ferrous: Convert lock + '{fieldName}' to Mutex<T>",
                    createChangedDocument: _ => Task.FromResult(ApplyLockToMutex(context.Document, root, owner!, gateField!, dataField, lockStmt)),
                    equivalenceKey: "Ferrous.Migrate.LockToMutex"));
        }
    }

    private static bool TryFindRecordHierarchy(
        SyntaxNode root,
        RecordDeclarationSyntax baseRecord,
        out List<RecordDeclarationSyntax> derivedCases)
    {
        derivedCases = [];
        if (!baseRecord.Modifiers.Any(SyntaxKind.AbstractKeyword))
        {
            return false;
        }

        string baseName = baseRecord.Identifier.ValueText;
        SyntaxNode? container = baseRecord.Parent;
        if (container is null)
        {
            return false;
        }

        foreach (RecordDeclarationSyntax sibling in container.ChildNodes().OfType<RecordDeclarationSyntax>())
        {
            if (sibling == baseRecord || sibling.BaseList is null)
            {
                continue;
            }

            bool inheritsBase = sibling.BaseList.Types.Any(t =>
                string.Equals(t.Type.ToString().Trim(), baseName, StringComparison.Ordinal));
            if (inheritsBase)
            {
                derivedCases.Add(sibling);
            }
        }

        return derivedCases.Count > 0;
    }

    private static Document ApplyRecordHierarchyToUnion(
        Document document,
        SyntaxNode root,
        RecordDeclarationSyntax baseRecord,
        List<RecordDeclarationSyntax> derivedCases)
    {
        string unionName = baseRecord.Identifier.ValueText;
        string accessibility = baseRecord.Modifiers.Any(SyntaxKind.InternalKeyword) ? "internal" : "public";

        var sb = new StringBuilder();
        sb.AppendLine("[DiscriminatedUnion]");
        sb.Append(accessibility).Append(" readonly partial struct ").AppendLine(unionName);
        sb.AppendLine("{");

        foreach (RecordDeclarationSyntax derived in derivedCases)
        {
            string caseName = derived.Identifier.ValueText;
            string parameters = derived.ParameterList?.ToString() ?? "()";
            sb.Append("    public static partial ").Append(unionName).Append(' ').Append(caseName).Append(parameters).AppendLine(";");
        }

        sb.AppendLine("}");

        MemberDeclarationSyntax unionDecl = SyntaxFactory.ParseMemberDeclaration(sb.ToString())!
            .WithTriviaFrom(baseRecord);

        var toRemove = new HashSet<SyntaxNode>(derivedCases);
        SyntaxNode updatedRoot = root.ReplaceNodes(
            derivedCases.Cast<SyntaxNode>().Append(baseRecord),
            (original, _) => original == baseRecord ? unionDecl : null!);

        _ = toRemove;
        updatedRoot = EnsureUsing(updatedRoot, "Ferrous");
        return document.WithSyntaxRoot(updatedRoot);
    }

    private static bool TryFindLockTarget(
        LockStatementSyntax lockStmt,
        out TypeDeclarationSyntax? owner,
        out FieldDeclarationSyntax? gateField,
        out FieldDeclarationSyntax? dataField)
    {
        owner = lockStmt.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        gateField = null;
        dataField = null;

        if (owner is null || lockStmt.Expression is not IdentifierNameSyntax gateId)
        {
            return false;
        }

        string gateName = gateId.Identifier.ValueText;
        List<FieldDeclarationSyntax> fields = [.. owner.Members.OfType<FieldDeclarationSyntax>()];

        gateField = fields.FirstOrDefault(f =>
            f.Declaration.Variables.Count == 1
            && string.Equals(f.Declaration.Variables[0].Identifier.ValueText, gateName, StringComparison.Ordinal));

        if (gateField is null)
        {
            return false;
        }

        FieldDeclarationSyntax resolvedGate = gateField;
        HashSet<string> referencedIds = new(
            lockStmt.Statement.DescendantNodes().OfType<IdentifierNameSyntax>().Select(id => id.Identifier.ValueText),
            StringComparer.Ordinal);

        dataField = fields.FirstOrDefault(f =>
            f != resolvedGate
            && f.Declaration.Variables.Count == 1
            && !f.Modifiers.Any(SyntaxKind.ConstKeyword)
            && !f.Modifiers.Any(SyntaxKind.StaticKeyword)
            && referencedIds.Contains(f.Declaration.Variables[0].Identifier.ValueText));

        return dataField is not null;
    }

    private static Document ApplyLockToMutex(
        Document document,
        SyntaxNode root,
        TypeDeclarationSyntax owner,
        FieldDeclarationSyntax gateField,
        FieldDeclarationSyntax dataField,
        LockStatementSyntax lockStmt)
    {
        string fieldName = dataField.Declaration.Variables[0].Identifier.ValueText;
        string fieldType = dataField.Declaration.Type.ToString().Trim();
        string initExpr = dataField.Declaration.Variables[0].Initializer?.Value.ToString() ?? "default!";

        FieldDeclarationSyntax mutexField = (FieldDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(
            $"    private readonly Mutex<{fieldType}> {fieldName} = new({initExpr});\n")!;

        string gateName = ((IdentifierNameSyntax)lockStmt.Expression).Identifier.ValueText;
        var rewriter = new LockToMutexRewriter(gateName, fieldName, gateField, dataField, mutexField);
        SyntaxNode updatedOwner = rewriter.Visit(owner);

        SyntaxNode updatedRoot = root.ReplaceNode(owner, updatedOwner);
        updatedRoot = EnsureUsing(updatedRoot, "Ferrous.Concurrency");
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

    private sealed class LockToMutexRewriter(
        string gateName,
        string fieldName,
        FieldDeclarationSyntax gateField,
        FieldDeclarationSyntax dataField,
        FieldDeclarationSyntax mutexField) : CSharpSyntaxRewriter
    {
        private bool _insideLock;

        public override SyntaxNode? VisitFieldDeclaration(FieldDeclarationSyntax node)
        {
            if (node == gateField)
            {
                return null;
            }

            if (node == dataField)
            {
                return mutexField;
            }

            return base.VisitFieldDeclaration(node);
        }

        public override SyntaxNode? VisitLockStatement(LockStatementSyntax node)
        {
            if (node.Expression is not IdentifierNameSyntax id
                || !string.Equals(id.Identifier.ValueText, gateName, StringComparison.Ordinal))
            {
                return base.VisitLockStatement(node);
            }

            bool prev = _insideLock;
            _insideLock = true;
            StatementSyntax visitedBody = (StatementSyntax)Visit(node.Statement)!;
            _insideLock = prev;

            string bodyText = visitedBody.ToFullString().Trim();
            StatementSyntax replacement = SyntaxFactory.ParseStatement(
                $"using (var guard = {fieldName}.Lock())\n{bodyText}")
                .WithTriviaFrom(node);
            return replacement;
        }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            if (_insideLock && string.Equals(node.Identifier.ValueText, fieldName, StringComparison.Ordinal))
            {
                return SyntaxFactory.ParseExpression("guard.Value").WithTriviaFrom(node);
            }

            return base.VisitIdentifierName(node);
        }
    }
}
