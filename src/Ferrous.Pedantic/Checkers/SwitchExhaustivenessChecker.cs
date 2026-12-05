using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

internal static class SwitchExhaustivenessChecker
{
    public static void AnalyzeSwitchExpression(
        OperationAnalysisContext context,
        DiagnosticDescriptor rule,
        INamedTypeSymbol? exhaustiveAttr,
        INamedTypeSymbol? closedAttr,
        INamedTypeSymbol? runtimeClosedAttr)
    {
        var switchExpr = (ISwitchExpressionOperation)context.Operation;
        if (switchExpr.Value.Type is not INamedTypeSymbol targetType)
        {
            return;
        }

        if (targetType.TypeKind != TypeKind.Enum)
        {
            if (IsClosedHierarchy(targetType, closedAttr, runtimeClosedAttr))
            {
                AnalyzeClosedHierarchySwitchExpression(context, rule, switchExpr, targetType, exhaustiveAttr);
            }

            return;
        }

        bool requireExplicit = exhaustiveAttr is not null && PedanticSymbolHelpers.HasAttribute(targetType, exhaustiveAttr);
        var covered = new HashSet<object>();
        bool hasCatchAll = false;

        foreach (ISwitchExpressionArmOperation arm in switchExpr.Arms)
        {
            if (arm.Guard is not null)
            {
                continue;
            }

            if (arm.Pattern is IDiscardPatternOperation or IDeclarationPatternOperation { MatchesNull: true })
            {
                hasCatchAll = true;
                continue;
            }

            CollectEnumValues(arm.Pattern, covered);
        }

        if (hasCatchAll && !requireExplicit)
        {
            return;
        }

        DominatingEnumGuardCollector.CollectEliminatedValues(switchExpr, switchExpr.Value, covered);
        ReportMissingEnumMembers(context, rule, targetType, covered, switchExpr.Syntax.GetLocation());
    }

    public static void AnalyzeSwitchStatement(
        OperationAnalysisContext context,
        DiagnosticDescriptor rule,
        INamedTypeSymbol? exhaustiveAttr,
        INamedTypeSymbol? closedAttr,
        INamedTypeSymbol? runtimeClosedAttr)
    {
        var switchStmt = (ISwitchOperation)context.Operation;
        if (switchStmt.Value.Type is not INamedTypeSymbol targetType)
        {
            return;
        }

        if (targetType.TypeKind != TypeKind.Enum)
        {
            if (IsClosedHierarchy(targetType, closedAttr, runtimeClosedAttr))
            {
                AnalyzeClosedHierarchySwitchStatement(context, rule, switchStmt, targetType, exhaustiveAttr);
            }

            return;
        }

        bool requireExplicit = exhaustiveAttr is not null && PedanticSymbolHelpers.HasAttribute(targetType, exhaustiveAttr);
        var covered = new HashSet<object>();
        bool hasCatchAll = false;

        foreach (ISwitchCaseOperation switchCase in switchStmt.Cases)
        {
            foreach (ICaseClauseOperation clause in switchCase.Clauses)
            {
                if (clause is IDefaultCaseClauseOperation)
                {
                    hasCatchAll = true;
                    continue;
                }

                if (clause is ISingleValueCaseClauseOperation single && single.Value.ConstantValue is { HasValue: true, Value: not null })
                {
                    covered.Add(single.Value.ConstantValue.Value);
                }
                else if (clause is IPatternCaseClauseOperation patternClause && patternClause.Guard is null)
                {
                    if (patternClause.Pattern is IDiscardPatternOperation)
                    {
                        hasCatchAll = true;
                    }
                    else
                    {
                        CollectEnumValues(patternClause.Pattern, covered);
                    }
                }
            }
        }

        if (hasCatchAll && !requireExplicit)
        {
            return;
        }

        DominatingEnumGuardCollector.CollectEliminatedValues(switchStmt, switchStmt.Value, covered);
        ReportMissingEnumMembers(context, rule, targetType, covered, switchStmt.Syntax.GetLocation());
    }

    private static void AnalyzeClosedHierarchySwitchExpression(
        OperationAnalysisContext context,
        DiagnosticDescriptor rule,
        ISwitchExpressionOperation switchExpr,
        INamedTypeSymbol baseType,
        INamedTypeSymbol? exhaustiveAttr)
    {
        bool requireExplicit = exhaustiveAttr is not null && PedanticSymbolHelpers.HasAttribute(baseType, exhaustiveAttr);
        var covered = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        bool hasCatchAll = false;

        foreach (ISwitchExpressionArmOperation arm in switchExpr.Arms)
        {
            if (arm.Guard is not null)
            {
                continue;
            }

            if (arm.Pattern is IDiscardPatternOperation)
            {
                hasCatchAll = true;
                continue;
            }

            CollectPatternTypes(arm.Pattern, covered);
        }

        if (hasCatchAll && !requireExplicit)
        {
            return;
        }

        ReportMissingSubtypes(context, rule, baseType, covered, switchExpr.Syntax.GetLocation());
    }

    private static void AnalyzeClosedHierarchySwitchStatement(
        OperationAnalysisContext context,
        DiagnosticDescriptor rule,
        ISwitchOperation switchStmt,
        INamedTypeSymbol baseType,
        INamedTypeSymbol? exhaustiveAttr)
    {
        bool requireExplicit = exhaustiveAttr is not null && PedanticSymbolHelpers.HasAttribute(baseType, exhaustiveAttr);
        var covered = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        bool hasCatchAll = false;

        foreach (ISwitchCaseOperation switchCase in switchStmt.Cases)
        {
            foreach (ICaseClauseOperation clause in switchCase.Clauses)
            {
                if (clause is IDefaultCaseClauseOperation)
                {
                    hasCatchAll = true;
                    continue;
                }

                if (clause is IPatternCaseClauseOperation patternClause && patternClause.Guard is null)
                {
                    if (patternClause.Pattern is IDiscardPatternOperation)
                    {
                        hasCatchAll = true;
                    }
                    else
                    {
                        CollectPatternTypes(patternClause.Pattern, covered);
                    }
                }
            }
        }

        if (hasCatchAll && !requireExplicit)
        {
            return;
        }

        ReportMissingSubtypes(context, rule, baseType, covered, switchStmt.Syntax.GetLocation());
    }

    private static void CollectPatternTypes(IPatternOperation pattern, HashSet<ITypeSymbol> covered)
    {
        switch (pattern)
        {
            case ITypePatternOperation typePattern:
                covered.Add(typePattern.MatchedType);
                break;
            case IDeclarationPatternOperation declPattern when declPattern.MatchedType is not null:
                covered.Add(declPattern.MatchedType);
                break;
            case IRecursivePatternOperation recPattern when recPattern.MatchedType is not null:
                covered.Add(recPattern.MatchedType);
                break;
            case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.Or } orPattern:
                CollectPatternTypes(orPattern.LeftPattern, covered);
                CollectPatternTypes(orPattern.RightPattern, covered);
                break;
        }
    }

    private static void ReportMissingSubtypes(
        OperationAnalysisContext context,
        DiagnosticDescriptor rule,
        INamedTypeSymbol baseType,
        HashSet<ITypeSymbol> covered,
        Location location)
    {
        var derived = new List<INamedTypeSymbol>();
        CollectDerivedTypes(baseType.ContainingAssembly.GlobalNamespace, baseType, derived);
        if (derived.Count == 0)
        {
            return;
        }

        var missing = new List<string>();
        foreach (INamedTypeSymbol sub in derived)
        {
            bool handled = false;
            for (INamedTypeSymbol? cur = sub; cur is not null; cur = cur.BaseType)
            {
                if (covered.Contains(cur) || covered.Contains(cur.OriginalDefinition))
                {
                    handled = true;
                    break;
                }
            }

            if (!handled)
            {
                missing.Add($"'{sub.Name}'");
            }
        }

        if (missing.Count > 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                rule,
                location,
                baseType.Name,
                string.Join(", ", missing)));
        }
    }

    private static void CollectDerivedTypes(
        INamespaceOrTypeSymbol container,
        INamedTypeSymbol baseType,
        List<INamedTypeSymbol> results)
    {
        if (container is INamespaceSymbol ns)
        {
            foreach (INamespaceSymbol childNs in ns.GetNamespaceMembers())
            {
                CollectDerivedTypes(childNs, baseType, results);
            }

            foreach (INamedTypeSymbol type in ns.GetTypeMembers())
            {
                CollectDerivedTypes(type, baseType, results);
            }
        }
        else if (container is INamedTypeSymbol named)
        {
            if (!named.IsAbstract && DerivesFrom(named, baseType))
            {
                results.Add(named);
            }

            foreach (INamedTypeSymbol nested in named.GetTypeMembers())
            {
                CollectDerivedTypes(nested, baseType, results);
            }
        }
    }

    private static bool IsClosedHierarchy(
        INamedTypeSymbol type,
        INamedTypeSymbol? closedAttr,
        INamedTypeSymbol? runtimeClosedAttr)
    {
        if (!type.IsAbstract)
        {
            return false;
        }

        return (closedAttr is not null && PedanticSymbolHelpers.HasAttribute(type, closedAttr))
            || (runtimeClosedAttr is not null && PedanticSymbolHelpers.HasAttribute(type, runtimeClosedAttr));
    }

    private static bool DerivesFrom(INamedTypeSymbol candidate, INamedTypeSymbol baseType)
    {
        for (INamedTypeSymbol? cur = candidate.BaseType; cur is not null; cur = cur.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(cur.OriginalDefinition, baseType.OriginalDefinition))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectEnumValues(IPatternOperation pattern, HashSet<object> covered)
    {
        switch (pattern)
        {
            case IConstantPatternOperation constant when constant.Value.ConstantValue is { HasValue: true, Value: not null }:
                covered.Add(constant.Value.ConstantValue.Value);
                break;
            case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.Or } orPattern:
                CollectEnumValues(orPattern.LeftPattern, covered);
                CollectEnumValues(orPattern.RightPattern, covered);
                break;
        }
    }

    private static void ReportMissingEnumMembers(
        OperationAnalysisContext context,
        DiagnosticDescriptor rule,
        INamedTypeSymbol enumType,
        HashSet<object> covered,
        Location location)
    {
        var missing = new List<string>();
        foreach (ISymbol member in enumType.GetMembers())
        {
            if (member is IFieldSymbol field && field.HasConstantValue && field.ConstantValue is not null)
            {
                if (!covered.Contains(field.ConstantValue))
                {
                    missing.Add($"'{field.Name}'");
                }
            }
        }

        if (missing.Count > 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                rule,
                location,
                enumType.Name,
                string.Join(", ", missing)));
        }
    }
}
