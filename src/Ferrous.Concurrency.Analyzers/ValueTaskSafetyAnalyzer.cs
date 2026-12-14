using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0507</c>) preventing <c>ValueTask</c>/<c>ValueTask&lt;T&gt;</c>
/// undefined behavior and pool corruption:
/// <list type="bullet">
///   <item><description>Double-<c>await</c>ing or reusing a consumed <c>ValueTask</c> (after <c>await</c> or <c>.AsTask()</c>).</description></item>
///   <item><description>Storing a <c>ValueTask</c> in a field or property.</description></item>
///   <item><description>Calling <c>.Result</c> or <c>.GetAwaiter().GetResult()</c> on an unguarded <c>ValueTask</c> (even in synchronous code).</description></item>
/// </list>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ValueTaskSafetyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for unsafe <c>ValueTask</c> / <c>ValueTask&lt;T&gt;</c> usage.</summary>
    public const string DiagnosticId = FerrousDiagnostics.ValueTaskSafetyViolation;

    private const string HelpUri = "https://github.com/bradwestness/Ferrous/wiki/Concurrency-Analyzers";

    /// <summary>FE0507: Unsafe ValueTask reuse, field storage, or blocking Result access.</summary>
    public static readonly DiagnosticDescriptor ValueTaskSafetyRule = new(
        id: DiagnosticId,
        title: "Unsafe ValueTask consumption, storage, or blocking access",
        messageFormat: "{0}; help: await a 'ValueTask' at most once, call '.AsTask()' if you need to store or await it multiple times, and never read '.Result' without checking 'IsCompletedSuccessfully'",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(ValueTaskSafetyRule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            INamedTypeSymbol? vt = compilationContext.Compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask");
            INamedTypeSymbol? vtT = compilationContext.Compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1");
            if (vt is null && vtT is null)
            {
                return;
            }

            compilationContext.RegisterSymbolAction(ctx => AnalyzeField(ctx, vt, vtT), SymbolKind.Field);
            compilationContext.RegisterSymbolAction(ctx => AnalyzeProperty(ctx, vt, vtT), SymbolKind.Property);
            compilationContext.RegisterOperationAction(ctx => AnalyzeBlockingResult(ctx, vt, vtT), OperationKind.PropertyReference);
            compilationContext.RegisterOperationAction(ctx => AnalyzeGetResultCall(ctx, vt, vtT), OperationKind.Invocation);
            compilationContext.RegisterOperationBlockAction(
                ctx => ValueTaskDoubleConsumeAnalyzer.AnalyzeDoubleConsume(ctx, ValueTaskSafetyRule, vt, vtT));
        });
    }

    internal static bool IsValueTask(ITypeSymbol? type, INamedTypeSymbol? vt, INamedTypeSymbol? vtT)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        return (vt is not null && SymbolEqualityComparer.Default.Equals(named, vt))
            || (vtT is not null && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, vtT));
    }

    private static void AnalyzeField(SymbolAnalysisContext context, INamedTypeSymbol? vt, INamedTypeSymbol? vtT)
    {
        var field = (IFieldSymbol)context.Symbol;
        if (field.IsImplicitlyDeclared || !IsValueTask(field.Type, vt, vtT))
        {
            return;
        }

        Location loc = field.Locations.Length > 0 ? field.Locations[0] : Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            ValueTaskSafetyRule,
            loc,
            $"storing '{field.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' in field '{field.Name}' risks double-consumption or pool corruption"));
    }

    private static void AnalyzeProperty(SymbolAnalysisContext context, INamedTypeSymbol? vt, INamedTypeSymbol? vtT)
    {
        var prop = (IPropertySymbol)context.Symbol;
        if (prop.IsImplicitlyDeclared || !IsValueTask(prop.Type, vt, vtT))
        {
            return;
        }

        // Only flag auto-properties / stored properties (not computed expression-bodied getters).
        if (prop.SetMethod is null && prop.GetMethod is not null && !IsAutoProperty(prop))
        {
            return;
        }

        Location loc = prop.Locations.Length > 0 ? prop.Locations[0] : Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            ValueTaskSafetyRule,
            loc,
            $"storing '{prop.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' in property '{prop.Name}' risks double-consumption or pool corruption"));
    }

    private static bool IsAutoProperty(IPropertySymbol prop)
    {
        foreach (SyntaxReference sr in prop.DeclaringSyntaxReferences)
        {
            if (sr.GetSyntax() is PropertyDeclarationSyntax { AccessorList: { } list }
                && list.Accessors.Any(static a => a.Body is null && a.ExpressionBody is null))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeBlockingResult(OperationAnalysisContext context, INamedTypeSymbol? vt, INamedTypeSymbol? vtT)
    {
        var propRef = (IPropertyReferenceOperation)context.Operation;
        if (propRef.Property.Name != "Result"
            || propRef.Instance is null
            || !IsValueTask(propRef.Instance.Type, vt, vtT))
        {
            return;
        }

        if (IsGuardedByIsCompleted(propRef.Syntax, propRef.Instance.Syntax.ToString()))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ValueTaskSafetyRule,
            propRef.Syntax.GetLocation(),
            $"calling '.Result' on unguarded ValueTask '{propRef.Instance.Syntax}' is undefined behavior if incomplete"));
    }

    private static void AnalyzeGetResultCall(OperationAnalysisContext context, INamedTypeSymbol? vt, INamedTypeSymbol? vtT)
    {
        var inv = (IInvocationOperation)context.Operation;
        if (inv.TargetMethod.Name != "GetResult"
            || inv.Instance is not IInvocationOperation { TargetMethod.Name: "GetAwaiter", Instance: not null } getAwaiter
            || !IsValueTask(getAwaiter.Instance.Type, vt, vtT))
        {
            return;
        }

        if (getAwaiter.Instance is IInvocationOperation { TargetMethod.Name: "Preserve" })
        {
            return;
        }

        if (IsGuardedByIsCompleted(inv.Syntax, getAwaiter.Instance.Syntax.ToString()))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ValueTaskSafetyRule,
            inv.Syntax.GetLocation(),
            $"calling '.GetAwaiter().GetResult()' on unguarded ValueTask '{getAwaiter.Instance.Syntax}' is undefined behavior if incomplete"));
    }

    private static bool IsGuardedByIsCompleted(SyntaxNode node, string targetText)
    {
        for (SyntaxNode? cur = node.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is IfStatementSyntax ifStmt)
            {
                if (ifStmt.Statement.Span.Contains(node.Span)
                    && ConditionChecksCompleted(ifStmt.Condition, targetText))
                {
                    return true;
                }

                if (ifStmt.Else is not null
                    && ifStmt.Else.Statement.Span.Contains(node.Span)
                    && ConditionChecksNegatedCompleted(ifStmt.Condition, targetText))
                {
                    return true;
                }
            }

            if (cur is ConditionalExpressionSyntax ternary
                && ternary.WhenTrue.Span.Contains(node.Span)
                && ConditionChecksCompleted(ternary.Condition, targetText))
            {
                return true;
            }

            if (cur is BlockSyntax block && HasPriorNegatedCompletedExit(block, node, targetText))
            {
                return true;
            }

            if (cur is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)
            {
                break;
            }
        }

        return false;
    }

    private static bool HasPriorNegatedCompletedExit(BlockSyntax block, SyntaxNode node, string targetText)
    {
        foreach (StatementSyntax stmt in block.Statements)
        {
            if (stmt.Span.Contains(node.Span) || stmt.SpanStart >= node.SpanStart)
            {
                break;
            }

            if (stmt is IfStatementSyntax priorIf
                && ConditionChecksNegatedCompleted(priorIf.Condition, targetText)
                && AlwaysExits(priorIf.Statement))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ConditionChecksNegatedCompleted(ExpressionSyntax condition, string targetText)
    {
        string text = condition.ToString();
        if (!text.Contains($"{targetText}.IsCompleted", System.StringComparison.Ordinal))
        {
            return false;
        }

        return text.StartsWith("!", System.StringComparison.Ordinal)
            || text.Contains("== false", System.StringComparison.Ordinal)
            || text.Contains("is false", System.StringComparison.Ordinal);
    }

    private static bool AlwaysExits(StatementSyntax statement)
    {
        return statement switch
        {
            ReturnStatementSyntax or ThrowStatementSyntax => true,
            BlockSyntax b when b.Statements.Count > 0 => AlwaysExits(b.Statements[b.Statements.Count - 1]),
            _ => false,
        };
    }

    private static bool ConditionChecksCompleted(ExpressionSyntax condition, string targetText)
    {
        string text = condition.ToString();
        return text.Contains($"{targetText}.IsCompleted", System.StringComparison.Ordinal);
    }
}
