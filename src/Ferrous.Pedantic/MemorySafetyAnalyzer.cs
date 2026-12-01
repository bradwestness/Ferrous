using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer enforcing low-level memory safety:
/// <list type="bullet">
///   <item><description><c>FE0430</c>: Dangling <c>fixed</c> pointer escape or <c>stackalloc</c> inside a loop (Rust <c>E0597</c>).</description></item>
///   <item><description><c>FE0431</c>: Unsafe type reinterpretation via <c>Unsafe.As</c> or <c>MemoryMarshal.Cast</c> (Rust <c>transmute</c> safety).</description></item>
/// </list>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MemorySafetyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for dangling <c>fixed</c> pointer escapes or <c>stackalloc</c> in a loop.</summary>
    public const string DanglingPointerOrStackallocDiagnosticId = FerrousDiagnostics.UnsafeStackOrPinnedMemory;

    /// <summary>Diagnostic ID for unsafe <c>Unsafe.As</c> / <c>MemoryMarshal.Cast</c> reinterpretation.</summary>
    public const string UnsafeReinterpretationDiagnosticId = FerrousDiagnostics.UnsafeMemoryTransmute;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor DanglingPointerRule = new(
        id: DanglingPointerOrStackallocDiagnosticId,
        title: "Dangling fixed pointer escape or stackalloc inside loop",
        messageFormat: "{0}; help: keep pinned pointers within their 'fixed' block and hoist 'stackalloc' outside loops",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor UnsafeReinterpretationRule = new(
        id: UnsafeReinterpretationDiagnosticId,
        title: "Unsafe type reinterpretation via Unsafe.As or MemoryMarshal.Cast",
        messageFormat: "reinterpreting '{0}' as '{1}' via '{2}' {3}; help: use matching unmanaged structs with explicit '[StructLayout]' or safe conversion APIs",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [
        DanglingPointerRule,
        UnsafeReinterpretationRule,
    ];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterSyntaxNodeAction(AnalyzeFixedStatement, SyntaxKind.FixedStatement);
        context.RegisterSyntaxNodeAction(
            AnalyzeStackAlloc,
            SyntaxKind.StackAllocArrayCreationExpression,
            SyntaxKind.ImplicitStackAllocArrayCreationExpression);
        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static void AnalyzeFixedStatement(SyntaxNodeAnalysisContext context)
    {
        var fixedStmt = (FixedStatementSyntax)context.Node;
        var fixedPtrNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (VariableDeclaratorSyntax v in fixedStmt.Declaration.Variables)
        {
            fixedPtrNames.Add(v.Identifier.ValueText);
        }

        if (fixedPtrNames.Count == 0)
        {
            return;
        }

        SemanticModel semanticModel = context.SemanticModel;
        foreach (AssignmentExpressionSyntax assign in fixedStmt.Statement.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            // Check if RHS references a fixed pointer variable
            bool usesFixedPtr = assign.Right.DescendantNodesAndSelf()
                .OfType<IdentifierNameSyntax>()
                .Any(id => fixedPtrNames.Contains(id.Identifier.ValueText));

            if (!usesFixedPtr)
            {
                continue;
            }

            ISymbol? targetSymbol = semanticModel.GetSymbolInfo(assign.Left, context.CancellationToken).Symbol;
            if (targetSymbol is IFieldSymbol or IPropertySymbol)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DanglingPointerRule,
                    assign.GetLocation(),
                    $"pinned pointer escapes 'fixed' block via member '{targetSymbol.Name}'"));
            }
            else if (targetSymbol is ILocalSymbol local
                && local.DeclaringSyntaxReferences.Length > 0
                && !fixedStmt.Span.Contains(local.DeclaringSyntaxReferences[0].Span))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DanglingPointerRule,
                    assign.GetLocation(),
                    $"pinned pointer escapes 'fixed' block into outer local '{local.Name}'"));
            }
        }
    }

    private static void AnalyzeStackAlloc(SyntaxNodeAnalysisContext context)
    {
        for (SyntaxNode? current = context.Node.Parent; current is not null; current = current.Parent)
        {
            if (current is ForStatementSyntax or ForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DanglingPointerRule,
                    context.Node.GetLocation(),
                    "'stackalloc' inside a loop can overflow the call stack"));
                return;
            }

            if (current is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)
            {
                break;
            }
        }

        // Check for unbounded dynamic stackalloc T[size] outside loops
        if (context.Node is StackAllocArrayCreationExpressionSyntax { Type: ArrayTypeSyntax { RankSpecifiers.Count: > 0 } arrayType }
            && arrayType.RankSpecifiers[0].Sizes.Count == 1)
        {
            ExpressionSyntax sizeExpr = arrayType.RankSpecifiers[0].Sizes[0];
            if (sizeExpr is not OmittedArraySizeExpressionSyntax
                && !context.SemanticModel.GetConstantValue(sizeExpr, context.CancellationToken).HasValue
                && !HasUpperBoundGuard(context.Node, sizeExpr.ToString()))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DanglingPointerRule,
                    context.Node.GetLocation(),
                    $"unbounded dynamic 'stackalloc' of length '{sizeExpr}' can throw an uncatchable StackOverflowException"));
            }
        }
    }

    private static bool HasUpperBoundGuard(SyntaxNode stackAllocNode, string sizeText)
    {
        for (SyntaxNode? node = stackAllocNode.Parent; node is not null; node = node.Parent)
        {
            if (node is IfStatementSyntax ifStmt
                && ifStmt.Statement.Span.Contains(stackAllocNode.Span)
                && ConditionBoundsUpper(ifStmt.Condition, sizeText))
            {
                return true;
            }

            if (node is ConditionalExpressionSyntax ternary
                && ternary.WhenTrue.Span.Contains(stackAllocNode.Span)
                && ConditionBoundsUpper(ternary.Condition, sizeText))
            {
                return true;
            }

            if (node is BlockSyntax block)
            {
                foreach (StatementSyntax stmt in block.Statements)
                {
                    if (stmt.SpanStart >= stackAllocNode.SpanStart)
                    {
                        break;
                    }

                    if (stmt is IfStatementSyntax guardIf
                        && IsEarlyExit(guardIf.Statement)
                        && ConditionChecksTooLarge(guardIf.Condition, sizeText))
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

    private static bool ConditionBoundsUpper(ExpressionSyntax condition, string sizeText)
    {
        foreach (BinaryExpressionSyntax bin in condition.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>())
        {
            if ((bin.IsKind(SyntaxKind.LessThanOrEqualExpression) || bin.IsKind(SyntaxKind.LessThanExpression))
                && bin.Left.ToString() == sizeText)
            {
                return true;
            }
        }

        foreach (IsPatternExpressionSyntax isPat in condition.DescendantNodesAndSelf().OfType<IsPatternExpressionSyntax>())
        {
            if (isPat.Expression.ToString() == sizeText
                && isPat.Pattern.ToString().Contains("<", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ConditionChecksTooLarge(ExpressionSyntax condition, string sizeText)
    {
        foreach (BinaryExpressionSyntax bin in condition.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>())
        {
            if ((bin.IsKind(SyntaxKind.GreaterThanExpression) || bin.IsKind(SyntaxKind.GreaterThanOrEqualExpression))
                && bin.Left.ToString() == sizeText)
            {
                return true;
            }
        }

        foreach (IsPatternExpressionSyntax isPat in condition.DescendantNodesAndSelf().OfType<IsPatternExpressionSyntax>())
        {
            if (isPat.Expression.ToString() == sizeText
                && isPat.Pattern.ToString().Contains(">", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsEarlyExit(StatementSyntax statement) => statement switch
    {
        ReturnStatementSyntax or ThrowStatementSyntax => true,
        BlockSyntax block => block.Statements.Any(static s => s is ReturnStatementSyntax or ThrowStatementSyntax),
        _ => false,
    };

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        var inv = (IInvocationOperation)context.Operation;
        IMethodSymbol method = inv.TargetMethod;
        string? containingType = method.ContainingType?.ToDisplayString();

        if (containingType == "System.Runtime.CompilerServices.Unsafe"
            && method.Name == "As"
            && method.TypeArguments.Length == 2)
        {
            CheckReinterpretation(context, inv, method.TypeArguments[0], method.TypeArguments[1], "Unsafe.As");
        }
        else if (containingType == "System.Runtime.InteropServices.MemoryMarshal"
            && method.Name == "Cast"
            && method.TypeArguments.Length == 2)
        {
            CheckReinterpretation(context, inv, method.TypeArguments[0], method.TypeArguments[1], "MemoryMarshal.Cast");
        }
    }

    private static void CheckReinterpretation(
        OperationAnalysisContext context,
        IInvocationOperation inv,
        ITypeSymbol fromType,
        ITypeSymbol toType,
        string apiName)
    {
        if (SymbolEqualityComparer.Default.Equals(fromType, toType))
        {
            return;
        }

        if (fromType.TypeKind == TypeKind.TypeParameter || toType.TypeKind == TypeKind.TypeParameter)
        {
            return;
        }

        string? reason = null;
        if (fromType.IsReferenceType != toType.IsReferenceType)
        {
            reason = "mixes reference and value types";
        }
        else if (fromType.IsValueType && toType.IsValueType)
        {
            if (!fromType.IsUnmanagedType || !toType.IsUnmanagedType)
            {
                reason = "involves a managed struct containing object references";
            }
            else if (IsUserStructWithoutExplicitLayout(fromType) || IsUserStructWithoutExplicitLayout(toType))
            {
                reason = "relies on unspecified struct memory layout";
            }
        }

        if (reason is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                UnsafeReinterpretationRule,
                inv.Syntax.GetLocation(),
                fromType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                toType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                apiName,
                reason));
        }
    }

    private static bool IsUserStructWithoutExplicitLayout(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None } named)
        {
            return false;
        }

        string? ns = named.ContainingNamespace?.ToDisplayString();
        if (ns is not null && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal)))
        {
            return false;
        }

        // Structs with 0 or 1 primitive field have unambiguous layout.
        int instanceFieldCount = 0;
        foreach (ISymbol member in named.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: false, IsConst: false })
            {
                instanceFieldCount++;
            }
        }

        if (instanceFieldCount <= 1)
        {
            return false;
        }

        foreach (AttributeData attr in named.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.StructLayoutAttribute")
            {
                return false;
            }
        }

        return true;
    }
}
