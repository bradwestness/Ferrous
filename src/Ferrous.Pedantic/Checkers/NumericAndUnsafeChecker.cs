using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

internal static class NumericAndUnsafeChecker
{
    private static readonly HashSet<string> UnsafeInteropTypes =
    [
        "System.Runtime.CompilerServices.Unsafe",
        "System.Runtime.InteropServices.MemoryMarshal",
        "System.Runtime.InteropServices.Marshal",
    ];

    public static void CheckUnsafeInteropInvocation(
        OperationAnalysisContext context,
        IInvocationOperation invocation,
        DiagnosticDescriptor undocumentedUnsafeRule)
    {
        IMethodSymbol method = invocation.TargetMethod;
        string? interopType = method.ContainingType?.ToDisplayString();
        if (interopType is not null && UnsafeInteropTypes.Contains(interopType) && !HasSafetyComment(invocation.Syntax))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                undocumentedUnsafeRule,
                invocation.Syntax.GetLocation(),
                $"low-level memory call '{method.ContainingType!.Name}.{method.Name}()' is missing a '// SAFETY:' comment"));
        }
    }

    public static void CheckFloatHashKeyCreation(
        OperationAnalysisContext context,
        IObjectCreationOperation creation,
        DiagnosticDescriptor floatEqualityRule)
    {
        if (creation.Type is INamedTypeSymbol named && named.TypeArguments.Length > 0)
        {
            string orig = named.OriginalDefinition.ToDisplayString();
            if (orig is "System.Collections.Generic.Dictionary<TKey, TValue>"
                or "System.Collections.Generic.HashSet<T>"
                or "System.Collections.Concurrent.ConcurrentDictionary<TKey, TValue>")
            {
                SpecialType keyType = named.TypeArguments[0].SpecialType;
                if (keyType is SpecialType.System_Single or SpecialType.System_Double)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        floatEqualityRule,
                        creation.Syntax.GetLocation(),
                        $"using '{named.TypeArguments[0].Name}' as a key in '{named.Name}'"));
                }
            }
        }
    }

    public static void CheckLossyConversion(
        OperationAnalysisContext context,
        IConversionOperation conv,
        ITypeSymbol source,
        ITypeSymbol target,
        DiagnosticDescriptor lossyNumericCastRule)
    {
        if (!conv.IsImplicit && !conv.IsChecked && !conv.Operand.ConstantValue.HasValue
            && IsLossyOrSignChangingCast(source.SpecialType, target.SpecialType)
            && !LossyCastHelper.IsSafeOrIntentionalCast(conv, source.SpecialType, target.SpecialType))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                lossyNumericCastRule,
                conv.Syntax.GetLocation(),
                source.Name,
                target.Name));
        }
    }

    public static void AnalyzeBinary(
        OperationAnalysisContext context,
        INamedTypeSymbol? checkedAttr,
        DiagnosticDescriptor floatEqualityRule,
        DiagnosticDescriptor uncheckedArithmeticRule)
    {
        var binary = (IBinaryOperation)context.Operation;

        if (binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals
            && (IsFloatType(binary.LeftOperand.Type) || IsFloatType(binary.RightOperand.Type)))
        {
            string op = binary.OperatorKind == BinaryOperatorKind.Equals ? "==" : "!=";
            context.ReportDiagnostic(Diagnostic.Create(
                floatEqualityRule,
                binary.Syntax.GetLocation(),
                $"direct floating-point '{op}' comparison"));
            return;
        }

        if (!binary.IsChecked
            && binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply
            && IsIntegralType(binary.Type)
            && PedanticSymbolHelpers.IsInAttributeScope(context.ContainingSymbol, checkedAttr, checkContainingType: true))
        {
            string op = binary.OperatorKind switch
            {
                BinaryOperatorKind.Add => "+",
                BinaryOperatorKind.Subtract => "-",
                _ => "*",
            };
            context.ReportDiagnostic(Diagnostic.Create(
                uncheckedArithmeticRule,
                binary.Syntax.GetLocation(),
                op,
                context.ContainingSymbol.Name));
        }
    }

    public static void AnalyzeCompoundAssignment(
        OperationAnalysisContext context,
        INamedTypeSymbol? checkedAttr,
        DiagnosticDescriptor uncheckedArithmeticRule)
    {
        var compound = (ICompoundAssignmentOperation)context.Operation;
        if (!compound.IsChecked
            && compound.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply
            && IsIntegralType(compound.Type)
            && PedanticSymbolHelpers.IsInAttributeScope(context.ContainingSymbol, checkedAttr, checkContainingType: true))
        {
            string op = compound.OperatorKind switch
            {
                BinaryOperatorKind.Add => "+=",
                BinaryOperatorKind.Subtract => "-=",
                _ => "*=",
            };
            context.ReportDiagnostic(Diagnostic.Create(
                uncheckedArithmeticRule,
                compound.Syntax.GetLocation(),
                op,
                context.ContainingSymbol.Name));
        }
    }

    public static void AnalyzeUnsafeSyntax(SyntaxNodeAnalysisContext context, DiagnosticDescriptor undocumentedUnsafeRule)
    {
        if (context.Node is UnsafeStatementSyntax unsafeStmt)
        {
            if (!HasSafetyComment(unsafeStmt))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    undocumentedUnsafeRule,
                    unsafeStmt.UnsafeKeyword.GetLocation(),
                    "'unsafe' block is missing a '// SAFETY:' comment"));
            }

            return;
        }

        SyntaxTokenList modifiers = context.Node switch
        {
            BaseTypeDeclarationSyntax typeDecl => typeDecl.Modifiers,
            MethodDeclarationSyntax methodDecl => methodDecl.Modifiers,
            _ => default,
        };

        foreach (SyntaxToken modifier in modifiers)
        {
            if (modifier.IsKind(SyntaxKind.UnsafeKeyword))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    undocumentedUnsafeRule,
                    modifier.GetLocation(),
                    "overbroad 'unsafe' modifier on declaration"));
                break;
            }
        }
    }

    private static bool HasSafetyComment(SyntaxNode node)
    {
        for (SyntaxNode? current = node; current is not null; current = current.Parent)
        {
            foreach (SyntaxTrivia trivia in current.GetLeadingTrivia())
            {
                if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
                {
                    if (trivia.ToString().IndexOf("SAFETY:", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }

            if (current is StatementSyntax)
            {
                break;
            }
        }

        return false;
    }

    private static bool IsLossyOrSignChangingCast(SpecialType source, SpecialType target)
    {
        if (source == target)
        {
            return false;
        }

        if (source is SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal)
        {
            return IsIntegralSpecialType(target)
                || (source == SpecialType.System_Double && target == SpecialType.System_Single);
        }

        if (!IsIntegralSpecialType(source) || !IsIntegralSpecialType(target))
        {
            return false;
        }

        (int srcBits, bool srcSigned) = GetIntegralInfo(source);
        (int dstBits, bool dstSigned) = GetIntegralInfo(target);

        if (dstBits < srcBits)
        {
            return true;
        }

        if (srcSigned != dstSigned && dstBits <= srcBits)
        {
            return true;
        }

        return srcSigned && !dstSigned;
    }

    private static (int Bits, bool Signed) GetIntegralInfo(SpecialType type) => type switch
    {
        SpecialType.System_SByte => (8, true),
        SpecialType.System_Byte => (8, false),
        SpecialType.System_Int16 => (16, true),
        SpecialType.System_UInt16 => (16, false),
        SpecialType.System_Int32 => (32, true),
        SpecialType.System_UInt32 => (32, false),
        SpecialType.System_Int64 => (64, true),
        SpecialType.System_UInt64 => (64, false),
        _ => (0, false),
    };

    private static bool IsIntegralType(ITypeSymbol? type)
    {
        return type is not null && IsIntegralSpecialType(type.SpecialType);
    }

    private static bool IsIntegralSpecialType(SpecialType type) => type is
        SpecialType.System_SByte or SpecialType.System_Byte or
        SpecialType.System_Int16 or SpecialType.System_UInt16 or
        SpecialType.System_Int32 or SpecialType.System_UInt32 or
        SpecialType.System_Int64 or SpecialType.System_UInt64;

    private static bool IsFloatType(ITypeSymbol? type)
    {
        return type?.SpecialType is SpecialType.System_Single or SpecialType.System_Double;
    }
}
