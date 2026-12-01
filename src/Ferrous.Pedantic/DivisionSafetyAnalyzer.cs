using System.Collections.Immutable;
using Ferrous.Pedantic.Checkers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0432</c>) flagging unguarded integer division (<c>/</c>)
/// or modulo (<c>%</c>) by a potentially zero denominator inside <c>[NoThrow]</c>,
/// <c>Result</c>-returning, or <c>[Checked]</c> scopes.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DivisionSafetyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for unguarded integer division or modulo by potentially zero denominator.</summary>
    public const string DiagnosticId = FerrousDiagnostics.UnguardedDivisionByZero;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor DivisionByZeroRule = new(
        id: DiagnosticId,
        title: "Unguarded integer division or modulo may throw DivideByZeroException",
        messageFormat: "unguarded integer '{0}' by '{1}' inside '{2}' may throw DivideByZeroException; help: guard '{1} != 0' or accept 'NonZero<T>'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [DivisionByZeroRule];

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
            Compilation compilation = compilationContext.Compilation;
            INamedTypeSymbol? noThrowAttr = compilation.GetTypeByMetadataName("Ferrous.NoThrowAttribute");
            INamedTypeSymbol? checkedAttr = compilation.GetTypeByMetadataName("Ferrous.CheckedAttribute");
            INamedTypeSymbol? resultType = compilation.GetTypeByMetadataName("Ferrous.Results.Result`2");
            INamedTypeSymbol? nonZeroType = compilation.GetTypeByMetadataName("Ferrous.Results.NonZero`1");

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeBinary(opContext, noThrowAttr, checkedAttr, resultType, nonZeroType),
                OperationKind.Binary);
        });
    }

    private static void AnalyzeBinary(
        OperationAnalysisContext context,
        INamedTypeSymbol? noThrowAttr,
        INamedTypeSymbol? checkedAttr,
        INamedTypeSymbol? resultType,
        INamedTypeSymbol? nonZeroType)
    {
        var binary = (IBinaryOperation)context.Operation;
        if (binary.OperatorKind is not (BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder))
        {
            return;
        }

        if (binary.Type is null || !IsIntegralType(binary.Type))
        {
            return;
        }

        bool inCheckedOrNoThrow = PedanticSymbolHelpers.IsInNoThrowOrResultMethod(context.ContainingSymbol, noThrowAttr, resultType)
            || PedanticSymbolHelpers.IsInAttributeScope(context.ContainingSymbol, checkedAttr, checkContainingType: true);
        if (!inCheckedOrNoThrow)
        {
            return;
        }

        // Non-zero compile-time constant denominator is always safe.
        if (binary.RightOperand.ConstantValue is { HasValue: true, Value: not null } cv && !IsZero(cv.Value))
        {
            return;
        }

        // Reading Value from Ferrous.Results.NonZero<T> is guaranteed non-zero.
        if (IsNonZeroValueAccess(binary.RightOperand, nonZeroType))
        {
            return;
        }

        if (IsGuardedNonZero(binary))
        {
            return;
        }

        string opSymbol = binary.OperatorKind == BinaryOperatorKind.Divide ? "/" : "%";
        context.ReportDiagnostic(Diagnostic.Create(
            DivisionByZeroRule,
            binary.Syntax.GetLocation(),
            opSymbol,
            binary.RightOperand.Syntax.ToString(),
            context.ContainingSymbol.Name));
    }

    private static bool IsNonZeroValueAccess(IOperation operand, INamedTypeSymbol? nonZeroType)
    {
        if (nonZeroType is null)
        {
            return false;
        }

        IOperation current = operand;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        if (current is IPropertyReferenceOperation { Property.Name: "Value", Instance.Type: INamedTypeSymbol instType }
            && SymbolEqualityComparer.Default.Equals(instType.OriginalDefinition, nonZeroType))
        {
            return true;
        }

        return false;
    }

    private static bool IsGuardedNonZero(IBinaryOperation binary)
    {
        string denomText = binary.RightOperand.Syntax.ToString();

        for (SyntaxNode? node = binary.Syntax.Parent; node is not null; node = node.Parent)
        {
            if (node is IfStatementSyntax ifStmt
                && ifStmt.Statement.Span.Contains(binary.Syntax.Span)
                && ConditionProvesNonZero(ifStmt.Condition, denomText))
            {
                return true;
            }

            if (node is ConditionalExpressionSyntax ternary
                && ternary.WhenTrue.Span.Contains(binary.Syntax.Span)
                && ConditionProvesNonZero(ternary.Condition, denomText))
            {
                return true;
            }

            if (node is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalAndExpression } andExpr
                && andExpr.Right.Span.Contains(binary.Syntax.Span)
                && ConditionProvesNonZero(andExpr.Left, denomText))
            {
                return true;
            }

            if (node is BlockSyntax block)
            {
                foreach (StatementSyntax stmt in block.Statements)
                {
                    if (stmt.SpanStart >= binary.Syntax.SpanStart)
                    {
                        break;
                    }

                    if (stmt is IfStatementSyntax guardIf
                        && IsEarlyExit(guardIf.Statement)
                        && ConditionChecksZero(guardIf.Condition, denomText))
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

    private static bool ConditionProvesNonZero(ExpressionSyntax condition, string denomText)
    {
        foreach (BinaryExpressionSyntax bin in condition.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>())
        {
            string left = bin.Left.ToString();
            string right = bin.Right.ToString();
            if (bin.IsKind(SyntaxKind.NotEqualsExpression)
                && ((left == denomText && right == "0") || (right == denomText && left == "0")))
            {
                return true;
            }

            if (bin.IsKind(SyntaxKind.GreaterThanExpression) && left == denomText && right == "0")
            {
                return true;
            }

            if (bin.IsKind(SyntaxKind.LessThanExpression) && left == denomText && right == "0")
            {
                return true;
            }
        }

        foreach (IsPatternExpressionSyntax isPat in condition.DescendantNodesAndSelf().OfType<IsPatternExpressionSyntax>())
        {
            if (isPat.Expression.ToString() != denomText)
            {
                continue;
            }

            string pat = isPat.Pattern.ToString().Trim();
            if (pat is "not 0" or "> 0" or "< 0")
            {
                return true;
            }
        }

        return false;
    }

    private static bool ConditionChecksZero(ExpressionSyntax condition, string denomText)
    {
        foreach (BinaryExpressionSyntax bin in condition.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>())
        {
            string left = bin.Left.ToString();
            string right = bin.Right.ToString();
            if (bin.IsKind(SyntaxKind.EqualsExpression)
                && ((left == denomText && right == "0") || (right == denomText && left == "0")))
            {
                return true;
            }

            if (bin.IsKind(SyntaxKind.LessThanOrEqualExpression) && left == denomText && right == "0")
            {
                return true;
            }
        }

        foreach (IsPatternExpressionSyntax isPat in condition.DescendantNodesAndSelf().OfType<IsPatternExpressionSyntax>())
        {
            if (isPat.Expression.ToString() != denomText)
            {
                continue;
            }

            string pat = isPat.Pattern.ToString().Trim();
            if (pat is "0" or "<= 0")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsEarlyExit(StatementSyntax statement)
    {
        return statement switch
        {
            ReturnStatementSyntax or ThrowStatementSyntax => true,
            BlockSyntax block => block.Statements.Any(static s => s is ReturnStatementSyntax or ThrowStatementSyntax),
            _ => false,
        };
    }

    private static bool IsZero(object value) => value switch
    {
        sbyte v => v == 0,
        byte v => v == 0,
        short v => v == 0,
        ushort v => v == 0,
        int v => v == 0,
        uint v => v == 0,
        long v => v == 0,
        ulong v => v == 0,
        _ => false,
    };

    private static bool IsIntegralType(ITypeSymbol type) => type.SpecialType is
        SpecialType.System_SByte or
        SpecialType.System_Byte or
        SpecialType.System_Int16 or
        SpecialType.System_UInt16 or
        SpecialType.System_Int32 or
        SpecialType.System_UInt32 or
        SpecialType.System_Int64 or
        SpecialType.System_UInt64 or
        SpecialType.System_IntPtr or
        SpecialType.System_UIntPtr;
}
