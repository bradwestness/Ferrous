using System.Collections.Concurrent;
using System.Collections.Immutable;
using Ferrous.Pedantic.Checkers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0429</c>) flagging unchecked non-constant integer-to-enum casts
/// on non-<c>[Flags]</c> enums without an <c>Enum.IsDefined</c> guard (Rust <c>TryFrom</c> parity).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UncheckedEnumCastAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for unchecked integer-to-enum casts.</summary>
    public const string DiagnosticId = FerrousDiagnostics.UncheckedEnumCast;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor UncheckedEnumCastRule = new(
        id: DiagnosticId,
        title: "Unchecked integer-to-enum cast may produce an undefined value",
        messageFormat: "unchecked cast from '{0}' to enum '{1}' may produce an undefined value; help: validate with 'Enum.IsDefined(typeof({1}), ...)' or 'Enum.IsDefined<{1}>(...)' before casting",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri,
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UncheckedEnumCastRule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            INamedTypeSymbol? flagsAttr = compilationContext.Compilation.GetTypeByMetadataName("System.FlagsAttribute");
            var fieldTracker = new EnumBackingFieldTracker();
            var pendingCasts = new ConcurrentBag<PendingEnumCast>();

            compilationContext.RegisterOperationBlockAction(blockContext =>
            {
                foreach (IOperation root in blockContext.OperationBlocks)
                {
                    fieldTracker.CollectPrivateFieldWrites(root);
                }
            });

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeConversion(opContext, flagsAttr, pendingCasts),
                OperationKind.Conversion);

            compilationContext.RegisterCompilationEndAction(endContext =>
            {
                foreach (PendingEnumCast cast in pendingCasts)
                {
                    if (fieldTracker.IsBackingFieldSafe(cast.BackingField, cast.EnumType))
                    {
                        continue;
                    }

                    endContext.ReportDiagnostic(Diagnostic.Create(
                        UncheckedEnumCastRule,
                        cast.Location,
                        cast.SourceTypeName,
                        cast.EnumType.Name));
                }
            });
        });
    }

    private static void AnalyzeConversion(
        OperationAnalysisContext context,
        INamedTypeSymbol? flagsAttr,
        ConcurrentBag<PendingEnumCast> pendingCasts)
    {
        var conv = (IConversionOperation)context.Operation;
        if (conv.IsImplicit)
        {
            return;
        }

        if (conv.Type is not INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
        {
            return;
        }

        if (conv.Operand.Type is null || !EnumBackingFieldTracker.IsIntegralType(conv.Operand.Type))
        {
            return;
        }

        // Compile-time constants (e.g., (MyEnum)0) are intentionally allowed.
        if (conv.Operand.ConstantValue.HasValue)
        {
            return;
        }

        // [Flags] enums support arbitrary bitwise combinations.
        if (flagsAttr is not null && HasAttribute(enumType, flagsAttr))
        {
            return;
        }

        if (!HasEnumMembers(enumType) || IsGuardedByEnumIsDefined(conv))
        {
            return;
        }

        IFieldSymbol? backingField = EnumBackingFieldTracker.TryGetPrivateBackingField(conv.Operand);
        string sourceTypeName = conv.Operand.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        if (backingField is not null)
        {
            pendingCasts.Add(new PendingEnumCast(conv.Syntax.GetLocation(), sourceTypeName, enumType, backingField));
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            UncheckedEnumCastRule,
            conv.Syntax.GetLocation(),
            sourceTypeName,
            enumType.Name));
    }

    private static bool IsGuardedByEnumIsDefined(IConversionOperation conv)
    {
        ISymbol? operandSymbol = ExtractSymbol(conv.Operand);
        if (operandSymbol is null)
        {
            return false;
        }

        for (SyntaxNode? node = conv.Syntax.Parent; node is not null; node = node.Parent)
        {
            if (node is IfStatementSyntax ifStmt
                && ifStmt.Statement.Span.Contains(conv.Syntax.Span)
                && ConditionChecksEnumIsDefined(ifStmt.Condition, operandSymbol.Name))
            {
                return true;
            }

            if (node is ConditionalExpressionSyntax ternary
                && ternary.WhenTrue.Span.Contains(conv.Syntax.Span)
                && ConditionChecksEnumIsDefined(ternary.Condition, operandSymbol.Name))
            {
                return true;
            }

            if (node is BlockSyntax block)
            {
                foreach (StatementSyntax stmt in block.Statements)
                {
                    if (stmt.SpanStart >= conv.Syntax.SpanStart)
                    {
                        break;
                    }

                    if (stmt is IfStatementSyntax guardIf
                        && IsEarlyExitStatement(guardIf.Statement)
                        && guardIf.Condition is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } notExpr
                        && ConditionChecksEnumIsDefined(notExpr.Operand, operandSymbol.Name))
                    {
                        return true;
                    }
                }
            }

            if (node is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)
            {
                break;
            }
        }

        return false;
    }

    private static bool ConditionChecksEnumIsDefined(ExpressionSyntax condition, string symbolName)
    {
        foreach (InvocationExpressionSyntax inv in condition.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            string exprText = inv.Expression.ToString();
            if (exprText.Contains("IsDefined", StringComparison.Ordinal)
                && inv.ArgumentList.Arguments.Any(a => a.Expression.ToString().Contains(symbolName, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsEarlyExitStatement(StatementSyntax statement)
    {
        return statement switch
        {
            ReturnStatementSyntax or ThrowStatementSyntax => true,
            BlockSyntax block => block.Statements.Any(static s => s is ReturnStatementSyntax or ThrowStatementSyntax),
            _ => false,
        };
    }

    private static ISymbol? ExtractSymbol(IOperation operation)
    {
        IOperation current = operation;
        while (current is IConversionOperation c)
        {
            current = c.Operand;
        }

        return current switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation param => param.Parameter,
            IFieldReferenceOperation field => field.Field,
            IPropertyReferenceOperation prop => prop.Property,
            _ => null,
        };
    }

    private static bool HasEnumMembers(INamedTypeSymbol enumType)
    {
        foreach (ISymbol member in enumType.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: true, HasConstantValue: true })
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol attributeSymbol)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, attributeSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private readonly struct PendingEnumCast(
        Location location,
        string sourceTypeName,
        INamedTypeSymbol enumType,
        IFieldSymbol backingField)
    {
        public Location Location { get; } = location;

        public string SourceTypeName { get; } = sourceTypeName;

        public INamedTypeSymbol EnumType { get; } = enumType;

        public IFieldSymbol BackingField { get; } = backingField;
    }
}
