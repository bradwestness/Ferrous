using System.Collections.Immutable;
using Ferrous.Pedantic.Checkers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0420</c>, inspired by <c>clippy::indexing_slicing</c>)
/// that flags unchecked array, list, span, and string indexing inside <c>[NoThrow]</c> or
/// <c>Result</c>-returning methods unless bounds are proven by an enclosing loop or guard.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class IndexingSafetyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for unchecked indexing inside <c>[NoThrow]</c> or <c>Result</c>-returning methods.</summary>
    public const string UncheckedIndexingDiagnosticId = FerrousDiagnostics.UncheckedIndexing;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor UncheckedIndexingRule = new(
        id: UncheckedIndexingDiagnosticId,
        title: "Avoid unchecked indexing in [NoThrow] or Result-returning methods",
        messageFormat: "unchecked indexing into '{0}' inside '{1}' may throw on out-of-bounds access; help: guard bounds explicitly or use '.Get(...)' returning 'Option<T>'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly HashSet<string> IndexedCollectionTypes =
    [
        "System.Collections.Generic.List<T>",
        "System.Collections.Generic.IList<T>",
        "System.Collections.Generic.IReadOnlyList<T>",
        "System.Span<T>",
        "System.ReadOnlySpan<T>",
        "System.String",
    ];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UncheckedIndexingRule];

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
            INamedTypeSymbol? resultType = compilation.GetTypeByMetadataName("Ferrous.Results.Result`2");

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeArrayAccess(opContext, noThrowAttr, resultType),
                OperationKind.ArrayElementReference);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeIndexerAccess(opContext, noThrowAttr, resultType),
                OperationKind.PropertyReference);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeSliceInvocation(opContext, noThrowAttr, resultType),
                OperationKind.Invocation);
        });
    }

    private static void AnalyzeSliceInvocation(
        OperationAnalysisContext context,
        INamedTypeSymbol? noThrowAttr,
        INamedTypeSymbol? resultType)
    {
        if (!PedanticSymbolHelpers.IsInNoThrowOrResultMethod(context.ContainingSymbol, noThrowAttr, resultType))
        {
            return;
        }

        var inv = (IInvocationOperation)context.Operation;
        if (inv.TargetMethod.Name != "Slice" || inv.Instance is null || inv.Arguments.Length == 0)
        {
            return;
        }

        string? origType = inv.TargetMethod.ContainingType?.OriginalDefinition?.ToDisplayString();
        if (origType is not ("System.Span<T>" or "System.ReadOnlySpan<T>" or "System.Memory<T>" or "System.ReadOnlyMemory<T>"))
        {
            return;
        }

        CheckIndexing(context, inv, inv.Instance, inv.Arguments[0].Value);
    }

    private static void AnalyzeArrayAccess(
        OperationAnalysisContext context,
        INamedTypeSymbol? noThrowAttr,
        INamedTypeSymbol? resultType)
    {
        if (!PedanticSymbolHelpers.IsInNoThrowOrResultMethod(context.ContainingSymbol, noThrowAttr, resultType))
        {
            return;
        }

        var arrayRef = (IArrayElementReferenceOperation)context.Operation;
        if (arrayRef.Indices.Length != 1)
        {
            return;
        }

        CheckIndexing(context, arrayRef, arrayRef.ArrayReference, arrayRef.Indices[0]);
    }

    private static void AnalyzeIndexerAccess(
        OperationAnalysisContext context,
        INamedTypeSymbol? noThrowAttr,
        INamedTypeSymbol? resultType)
    {
        if (!PedanticSymbolHelpers.IsInNoThrowOrResultMethod(context.ContainingSymbol, noThrowAttr, resultType))
        {
            return;
        }

        var propRef = (IPropertyReferenceOperation)context.Operation;
        if (!propRef.Property.IsIndexer || propRef.Instance is null || propRef.Arguments.Length != 1)
        {
            return;
        }

        string? origType = propRef.Property.ContainingType?.OriginalDefinition?.ToDisplayString();
        if (origType is null || !IndexedCollectionTypes.Contains(origType))
        {
            return;
        }

        CheckIndexing(context, propRef, propRef.Instance, propRef.Arguments[0].Value);
    }

    private static void CheckIndexing(
        OperationAnalysisContext context,
        IOperation accessOp,
        IOperation collectionOp,
        IOperation indexOp)
    {
        ISymbol? collectionSym = TryGetSymbol(collectionOp);
        if (collectionSym is not null && IsProvenInBounds(accessOp, collectionSym, indexOp))
        {
            return;
        }

        string targetName = collectionSym?.Name ?? collectionOp.Syntax.ToString();
        context.ReportDiagnostic(Diagnostic.Create(
            UncheckedIndexingRule,
            accessOp.Syntax.GetLocation(),
            targetName,
            $"{context.ContainingSymbol.Name}()"));
    }

    private static bool IsProvenInBounds(IOperation accessOp, ISymbol collectionSym, IOperation indexOp)
    {
        ISymbol? indexSym = TryGetSymbol(indexOp);
        int? constantIndex = TryGetNonNegativeConstant(indexOp);

        for (IOperation? current = accessOp.Parent; current is not null; current = current.Parent)
        {
            if (current is IForLoopOperation forLoop && indexSym is not null
                && IsSafeForLoop(forLoop, collectionSym, indexSym))
            {
                return true;
            }

            if (current is IConditionalOperation cond
                && IsDescendantOf(accessOp, cond.WhenTrue)
                && ConditionProvesInBounds(cond.Condition, collectionSym, indexSym, constantIndex))
            {
                return true;
            }

            if (current is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } andOp
                && IsDescendantOf(accessOp, andOp.RightOperand)
                && ConditionProvesInBounds(andOp.LeftOperand, collectionSym, indexSym, constantIndex))
            {
                return true;
            }

            if (current is IBlockOperation block
                && HasPrecedingEarlyReturnGuard(block, accessOp, collectionSym, indexSym, constantIndex))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSafeForLoop(IForLoopOperation forLoop, ISymbol collectionSym, ISymbol indexSym)
    {
        if (forLoop.Condition is null)
        {
            return false;
        }

        bool initializedNonNegative = false;
        foreach (IOperation before in forLoop.Before)
        {
            if (InitializesNonNegative(before, indexSym))
            {
                initializedNonNegative = true;
                break;
            }
        }

        return initializedNonNegative && ProvesUpperBound(forLoop.Condition, collectionSym, indexSym);
    }

    private static bool InitializesNonNegative(IOperation op, ISymbol indexSym)
    {
        if (op is IVariableDeclarationGroupOperation group)
        {
            foreach (IVariableDeclarationOperation decl in group.Declarations)
            {
                foreach (IVariableDeclaratorOperation d in decl.Declarators)
                {
                    if (SymbolEqualityComparer.Default.Equals(d.Symbol, indexSym)
                        && d.Initializer is not null
                        && TryGetNonNegativeConstant(d.Initializer.Value) is not null)
                    {
                        return true;
                    }
                }
            }
        }
        else if (op is IExpressionStatementOperation { Operation: ISimpleAssignmentOperation assign }
            && SymbolEqualityComparer.Default.Equals(TryGetSymbol(assign.Target), indexSym)
            && TryGetNonNegativeConstant(assign.Value) is not null)
        {
            return true;
        }

        return false;
    }

    private static bool ConditionProvesInBounds(
        IOperation condition,
        ISymbol collectionSym,
        ISymbol? indexSym,
        int? constantIndex)
    {
        if (indexSym is not null)
        {
            return ProvesLowerBound(condition, indexSym) && ProvesUpperBound(condition, collectionSym, indexSym);
        }

        if (constantIndex is int k)
        {
            return ProvesLengthGreaterThan(condition, collectionSym, k);
        }

        return false;
    }

    private static bool HasPrecedingEarlyReturnGuard(
        IBlockOperation block,
        IOperation accessOp,
        ISymbol collectionSym,
        ISymbol? indexSym,
        int? constantIndex)
    {
        foreach (IOperation stmt in block.Operations)
        {
            if (IsDescendantOf(accessOp, stmt))
            {
                break;
            }

            if (stmt is IConditionalOperation { WhenFalse: null } guard
                && EndsWithControlExit(guard.WhenTrue)
                && ConditionChecksOutOfBounds(guard.Condition, collectionSym, indexSym, constantIndex))
            {
                return true;
            }
        }

        return false;
    }

    private static bool EndsWithControlExit(IOperation op)
    {
        if (op is IReturnOperation or IThrowOperation or IBranchOperation)
        {
            return true;
        }

        if (op is IBlockOperation block && block.Operations.Length > 0)
        {
            return EndsWithControlExit(block.Operations[block.Operations.Length - 1]);
        }

        return false;
    }

    private static bool ConditionChecksOutOfBounds(
        IOperation condition,
        ISymbol collectionSym,
        ISymbol? indexSym,
        int? constantIndex)
    {
        if (indexSym is not null && condition is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } orOp)
        {
            bool leftLower = IsLessThanZero(orOp.LeftOperand, indexSym);
            bool rightUpper = IsGreaterOrEqualLength(orOp.RightOperand, collectionSym, indexSym);
            bool leftUpper = IsGreaterOrEqualLength(orOp.LeftOperand, collectionSym, indexSym);
            bool rightLower = IsLessThanZero(orOp.RightOperand, indexSym);
            return (leftLower && rightUpper) || (leftUpper && rightLower);
        }

        if (constantIndex is int k && condition is IBinaryOperation cmp)
        {
            if (IsCollectionLength(cmp.LeftOperand, collectionSym))
            {
                int? rhs = TryGetNonNegativeConstant(cmp.RightOperand);
                if (rhs is int r)
                {
                    return (cmp.OperatorKind == BinaryOperatorKind.LessThanOrEqual && r >= k)
                        || (cmp.OperatorKind == BinaryOperatorKind.LessThan && r > k)
                        || (cmp.OperatorKind == BinaryOperatorKind.Equals && k == 0 && r == 0);
                }
            }
        }

        return false;
    }

    private static bool ProvesLowerBound(IOperation expr, ISymbol indexSym)
    {
        if (expr is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } andOp)
        {
            return ProvesLowerBound(andOp.LeftOperand, indexSym) || ProvesLowerBound(andOp.RightOperand, indexSym);
        }

        if (expr is IBinaryOperation cmp)
        {
            // (uint)i < (uint)len proves both lower and upper bounds
            if (cmp.OperatorKind == BinaryOperatorKind.LessThan && IsUnsignedCastOf(cmp.LeftOperand, indexSym))
            {
                return true;
            }

            if (cmp.OperatorKind == BinaryOperatorKind.GreaterThanOrEqual
                && SymbolEqualityComparer.Default.Equals(TryGetSymbol(cmp.LeftOperand), indexSym)
                && TryGetNonNegativeConstant(cmp.RightOperand) is not null)
            {
                return true;
            }

            if (cmp.OperatorKind == BinaryOperatorKind.LessThanOrEqual
                && TryGetNonNegativeConstant(cmp.LeftOperand) is not null
                && SymbolEqualityComparer.Default.Equals(TryGetSymbol(cmp.RightOperand), indexSym))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ProvesUpperBound(IOperation expr, ISymbol collectionSym, ISymbol indexSym)
    {
        if (expr is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } andOp)
        {
            return ProvesUpperBound(andOp.LeftOperand, collectionSym, indexSym)
                || ProvesUpperBound(andOp.RightOperand, collectionSym, indexSym);
        }

        if (expr is IBinaryOperation cmp)
        {
            bool leftIsIdx = SymbolEqualityComparer.Default.Equals(TryGetSymbol(cmp.LeftOperand), indexSym)
                || IsUnsignedCastOf(cmp.LeftOperand, indexSym);
            if (cmp.OperatorKind == BinaryOperatorKind.LessThan && leftIsIdx && IsCollectionLength(cmp.RightOperand, collectionSym))
            {
                return true;
            }

            bool rightIsIdx = SymbolEqualityComparer.Default.Equals(TryGetSymbol(cmp.RightOperand), indexSym)
                || IsUnsignedCastOf(cmp.RightOperand, indexSym);
            if (cmp.OperatorKind == BinaryOperatorKind.GreaterThan && IsCollectionLength(cmp.LeftOperand, collectionSym) && rightIsIdx)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ProvesLengthGreaterThan(IOperation expr, ISymbol collectionSym, int k)
    {
        if (expr is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } andOp)
        {
            return ProvesLengthGreaterThan(andOp.LeftOperand, collectionSym, k)
                || ProvesLengthGreaterThan(andOp.RightOperand, collectionSym, k);
        }

        if (expr is IBinaryOperation cmp && IsCollectionLength(cmp.LeftOperand, collectionSym))
        {
            int? rhs = TryGetNonNegativeConstant(cmp.RightOperand);
            if (rhs is int r)
            {
                return (cmp.OperatorKind == BinaryOperatorKind.GreaterThan && r >= k)
                    || (cmp.OperatorKind == BinaryOperatorKind.GreaterThanOrEqual && r > k)
                    || (cmp.OperatorKind == BinaryOperatorKind.NotEquals && k == 0 && r == 0);
            }
        }

        return false;
    }

    private static bool IsLessThanZero(IOperation expr, ISymbol indexSym)
    {
        return expr is IBinaryOperation { OperatorKind: BinaryOperatorKind.LessThan } cmp
            && SymbolEqualityComparer.Default.Equals(TryGetSymbol(cmp.LeftOperand), indexSym)
            && TryGetNonNegativeConstant(cmp.RightOperand) == 0;
    }

    private static bool IsGreaterOrEqualLength(IOperation expr, ISymbol collectionSym, ISymbol indexSym)
    {
        return expr is IBinaryOperation { OperatorKind: BinaryOperatorKind.GreaterThanOrEqual } cmp
            && SymbolEqualityComparer.Default.Equals(TryGetSymbol(cmp.LeftOperand), indexSym)
            && IsCollectionLength(cmp.RightOperand, collectionSym);
    }

    private static bool IsUnsignedCastOf(IOperation op, ISymbol sym)
    {
        return op is IConversionOperation conv
            && conv.Type?.SpecialType is SpecialType.System_UInt32 or SpecialType.System_UInt64
            && SymbolEqualityComparer.Default.Equals(TryGetSymbol(conv.Operand), sym);
    }

    private static bool IsCollectionLength(IOperation op, ISymbol collectionSym)
    {
        while (op is IConversionOperation conv)
        {
            op = conv.Operand;
        }

        return op is IPropertyReferenceOperation prop
            && prop.Property.Name is "Length" or "Count"
            && prop.Instance is not null
            && SymbolEqualityComparer.Default.Equals(TryGetSymbol(prop.Instance), collectionSym);
    }

    private static ISymbol? TryGetSymbol(IOperation op)
    {
        while (op is IConversionOperation conv)
        {
            op = conv.Operand;
        }

        return op switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation param => param.Parameter,
            IFieldReferenceOperation field => field.Field,
            _ => null,
        };
    }

    private static int? TryGetNonNegativeConstant(IOperation op)
    {
        while (op is IConversionOperation conv)
        {
            op = conv.Operand;
        }

        if (op.ConstantValue is { HasValue: true, Value: int v } && v >= 0)
        {
            return v;
        }

        return null;
    }

    private static bool IsDescendantOf(IOperation node, IOperation ancestor)
    {
        for (IOperation? cur = node; cur is not null; cur = cur.Parent)
        {
            if (cur == ancestor)
            {
                return true;
            }
        }

        return false;
    }
}
