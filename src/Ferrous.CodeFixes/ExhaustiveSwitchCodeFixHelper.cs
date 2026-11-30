using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Pedantic;

/// <summary>
/// Scaffolding helpers for <c>FE0400</c> supporting <c>enum</c>, <c>[Closed]</c>/<c>closed</c>
/// hierarchies, and <c>[DiscriminatedUnion]</c> types across both switch expressions and statements.
/// </summary>
internal static class ExhaustiveSwitchCodeFixHelper
{
    public static async Task<Document> AddMissingSwitchExpressionArmsAsync(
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

        if (semanticModel.GetTypeInfo(switchExpr.GoverningExpression, cancellationToken).Type is not INamedTypeSymbol targetType)
        {
            return document;
        }

        List<PatternSyntax> missingPatterns = targetType.TypeKind == TypeKind.Enum
            ? GetMissingEnumPatterns(targetType, switchExpr.Arms.Select(static a => a.Pattern))
            : GetMissingSubtypePatterns(targetType, switchExpr.Arms.Select(static a => a.Pattern));

        if (missingPatterns.Count == 0)
        {
            return document;
        }

        var newArms = new List<SwitchExpressionArmSyntax>(switchExpr.Arms);
        foreach (PatternSyntax pattern in missingPatterns)
        {
            ThrowExpressionSyntax throwExpr = SyntaxFactory.ThrowExpression(
                SyntaxFactory.ObjectCreationExpression(SyntaxFactory.ParseTypeName("System.NotImplementedException"))
                    .WithArgumentList(SyntaxFactory.ArgumentList()));

            newArms.Add(SyntaxFactory.SwitchExpressionArm(pattern, throwExpr));
        }

        SwitchExpressionSyntax updated = switchExpr.WithArms(SyntaxFactory.SeparatedList(newArms));
        return document.WithSyntaxRoot(root.ReplaceNode(switchExpr, updated));
    }

    public static async Task<Document> AddMissingSwitchStatementCasesAsync(
        Document document,
        SwitchStatementSyntax switchStmt,
        CancellationToken cancellationToken)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        SemanticModel? semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || semanticModel is null)
        {
            return document;
        }

        if (semanticModel.GetTypeInfo(switchStmt.Expression, cancellationToken).Type is not INamedTypeSymbol targetType)
        {
            return document;
        }

        var existingLabels = switchStmt.Sections.SelectMany(static s => s.Labels).ToList();
        List<SwitchLabelSyntax> missingLabels = targetType.TypeKind == TypeKind.Enum
            ? GetMissingEnumCaseLabels(targetType, existingLabels)
            : GetMissingSubtypeCaseLabels(targetType, existingLabels);

        if (missingLabels.Count == 0)
        {
            return document;
        }

        var newSections = new List<SwitchSectionSyntax>(switchStmt.Sections);
        foreach (SwitchLabelSyntax label in missingLabels)
        {
            ThrowStatementSyntax throwStmt = SyntaxFactory.ThrowStatement(
                SyntaxFactory.ObjectCreationExpression(SyntaxFactory.ParseTypeName("System.NotImplementedException"))
                    .WithArgumentList(SyntaxFactory.ArgumentList()));

            newSections.Add(SyntaxFactory.SwitchSection(
                SyntaxFactory.SingletonList(label),
                SyntaxFactory.SingletonList<StatementSyntax>(throwStmt)));
        }

        SwitchStatementSyntax updated = switchStmt.WithSections(SyntaxFactory.List(newSections));
        return document.WithSyntaxRoot(root.ReplaceNode(switchStmt, updated));
    }

    private static List<PatternSyntax> GetMissingEnumPatterns(INamedTypeSymbol enumType, IEnumerable<PatternSyntax> existingPatterns)
    {
        var existingNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (PatternSyntax pattern in existingPatterns)
        {
            CollectEnumPatternNames(pattern, existingNames);
        }

        var missing = new List<PatternSyntax>();
        foreach (ISymbol member in enumType.GetMembers())
        {
            if (member is IFieldSymbol { HasConstantValue: true } field && !existingNames.Contains(field.Name))
            {
                MemberAccessExpressionSyntax patternExpr = SyntaxFactory.MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    SyntaxFactory.IdentifierName(enumType.Name),
                    SyntaxFactory.IdentifierName(field.Name));
                missing.Add(SyntaxFactory.ConstantPattern(patternExpr));
            }
        }

        return missing;
    }

    private static List<SwitchLabelSyntax> GetMissingEnumCaseLabels(INamedTypeSymbol enumType, List<SwitchLabelSyntax> existingLabels)
    {
        var existingNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (SwitchLabelSyntax label in existingLabels)
        {
            if (label is CaseSwitchLabelSyntax { Value: MemberAccessExpressionSyntax ma })
            {
                existingNames.Add(ma.Name.Identifier.ValueText);
            }
            else if (label is CasePatternSwitchLabelSyntax patternLabel)
            {
                CollectEnumPatternNames(patternLabel.Pattern, existingNames);
            }
        }

        var missing = new List<SwitchLabelSyntax>();
        foreach (ISymbol member in enumType.GetMembers())
        {
            if (member is IFieldSymbol { HasConstantValue: true } field && !existingNames.Contains(field.Name))
            {
                MemberAccessExpressionSyntax valueExpr = SyntaxFactory.MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    SyntaxFactory.IdentifierName(enumType.Name),
                    SyntaxFactory.IdentifierName(field.Name));
                missing.Add(SyntaxFactory.CaseSwitchLabel(valueExpr));
            }
        }

        return missing;
    }

    private static List<PatternSyntax> GetMissingSubtypePatterns(INamedTypeSymbol baseType, IEnumerable<PatternSyntax> existingPatterns)
    {
        var coveredNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (PatternSyntax pattern in existingPatterns)
        {
            CollectSubtypePatternNames(pattern, coveredNames);
        }

        var derived = new List<INamedTypeSymbol>();
        CollectDerivedTypes(baseType.ContainingAssembly.GlobalNamespace, baseType, derived);

        var missing = new List<PatternSyntax>();
        foreach (INamedTypeSymbol sub in derived)
        {
            if (!coveredNames.Contains(sub.Name))
            {
                missing.Add(SyntaxFactory.DeclarationPattern(
                    SyntaxFactory.ParseTypeName(FormatTypeName(baseType, sub)),
                    SyntaxFactory.DiscardDesignation()));
            }
        }

        return missing;
    }

    private static List<SwitchLabelSyntax> GetMissingSubtypeCaseLabels(INamedTypeSymbol baseType, List<SwitchLabelSyntax> existingLabels)
    {
        var coveredNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (SwitchLabelSyntax label in existingLabels)
        {
            if (label is CasePatternSwitchLabelSyntax patternLabel)
            {
                CollectSubtypePatternNames(patternLabel.Pattern, coveredNames);
            }
        }

        var derived = new List<INamedTypeSymbol>();
        CollectDerivedTypes(baseType.ContainingAssembly.GlobalNamespace, baseType, derived);

        var missing = new List<SwitchLabelSyntax>();
        foreach (INamedTypeSymbol sub in derived)
        {
            if (!coveredNames.Contains(sub.Name))
            {
                missing.Add(SyntaxFactory.CasePatternSwitchLabel(
                    SyntaxFactory.TypePattern(SyntaxFactory.ParseTypeName(FormatTypeName(baseType, sub))),
                    SyntaxFactory.Token(SyntaxKind.ColonToken)));
            }
        }

        return missing;
    }

    private static string FormatTypeName(INamedTypeSymbol baseType, INamedTypeSymbol sub)
    {
        if (SymbolEqualityComparer.Default.Equals(sub.ContainingType, baseType))
        {
            return $"{baseType.Name}.{sub.Name}";
        }

        return sub.Name;
    }

    private static void CollectEnumPatternNames(PatternSyntax pattern, HashSet<string> names)
    {
        switch (pattern)
        {
            case ConstantPatternSyntax { Expression: MemberAccessExpressionSyntax ma }:
                names.Add(ma.Name.Identifier.ValueText);
                break;
            case BinaryPatternSyntax { RawKind: (int)SyntaxKind.OrPattern } orPattern:
                CollectEnumPatternNames(orPattern.Left, names);
                CollectEnumPatternNames(orPattern.Right, names);
                break;
        }
    }

    private static void CollectSubtypePatternNames(PatternSyntax pattern, HashSet<string> names)
    {
        switch (pattern)
        {
            case TypePatternSyntax typePat:
                names.Add(GetSimpleTypeName(typePat.Type));
                break;
            case DeclarationPatternSyntax declPat:
                names.Add(GetSimpleTypeName(declPat.Type));
                break;
            case RecursivePatternSyntax { Type: not null } recPat:
                names.Add(GetSimpleTypeName(recPat.Type));
                break;
            case BinaryPatternSyntax { RawKind: (int)SyntaxKind.OrPattern } orPattern:
                CollectSubtypePatternNames(orPattern.Left, names);
                CollectSubtypePatternNames(orPattern.Right, names);
                break;
        }
    }

    private static string GetSimpleTypeName(TypeSyntax typeSyntax)
    {
        return typeSyntax switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            IdentifierNameSyntax id => id.Identifier.ValueText,
            GenericNameSyntax g => g.Identifier.ValueText,
            _ => typeSyntax.ToString(),
        };
    }

    private static void CollectDerivedTypes(INamespaceSymbol ns, INamedTypeSymbol baseType, List<INamedTypeSymbol> results)
    {
        foreach (INamedTypeSymbol type in ns.GetTypeMembers())
        {
            InspectTypeForDerived(type, baseType, results);
        }

        foreach (INamespaceSymbol child in ns.GetNamespaceMembers())
        {
            CollectDerivedTypes(child, baseType, results);
        }
    }

    private static void InspectTypeForDerived(INamedTypeSymbol candidate, INamedTypeSymbol baseType, List<INamedTypeSymbol> results)
    {
        if (!candidate.IsAbstract && InheritsFrom(candidate, baseType))
        {
            results.Add(candidate);
        }

        foreach (INamedTypeSymbol nested in candidate.GetTypeMembers())
        {
            InspectTypeForDerived(nested, baseType, results);
        }
    }

    private static bool InheritsFrom(INamedTypeSymbol candidate, INamedTypeSymbol baseType)
    {
        for (INamedTypeSymbol? cur = candidate.BaseType; cur is not null; cur = cur.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(cur, baseType)
                || SymbolEqualityComparer.Default.Equals(cur.OriginalDefinition, baseType.OriginalDefinition))
            {
                return true;
            }
        }

        return false;
    }
}
