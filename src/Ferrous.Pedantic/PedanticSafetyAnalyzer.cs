using System.Collections.Immutable;
using Ferrous.Pedantic.Checkers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer enforcing Rust-inspired panic-free, zero-allocation, numeric,
/// equality, and <c>unsafe</c> safety rules (<c>FE0410</c>–<c>FE0417</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PedanticSafetyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for calling known-throwing BCL APIs inside <c>[NoThrow]</c> or <c>Result</c>-returning methods.</summary>
    public const string ThrowingBclCallDiagnosticId = FerrousDiagnostics.ThrowingBclCallInNoThrow;

    /// <summary>Diagnostic ID for empty or swallowed <c>catch</c> blocks.</summary>
    public const string SwallowedExceptionDiagnosticId = FerrousDiagnostics.EmptyCatchBlock;

    /// <summary>Diagnostic ID for hidden defensive struct copies on <c>readonly</c> fields or <c>in</c> parameters.</summary>
    public const string DefensiveStructCopyDiagnosticId = FerrousDiagnostics.DefensiveStructCopy;

    /// <summary>Diagnostic ID for heap allocations or boxing inside <c>[NoAlloc]</c> methods.</summary>
    public const string AllocationInNoAllocDiagnosticId = FerrousDiagnostics.AllocationInNoAlloc;

    /// <summary>Diagnostic ID for unchecked integer arithmetic inside <c>[Checked]</c> scopes.</summary>
    public const string UncheckedArithmeticDiagnosticId = FerrousDiagnostics.UncheckedArithmetic;

    /// <summary>Diagnostic ID for lossy or sign-changing explicit numeric casts.</summary>
    public const string LossyNumericCastDiagnosticId = FerrousDiagnostics.LossyNumericCast;

    /// <summary>Diagnostic ID for direct floating-point equality comparisons or float hash keys.</summary>
    public const string FloatEqualityOrHashKeyDiagnosticId = FerrousDiagnostics.FloatingPointEquality;

    /// <summary>Diagnostic ID for undocumented <c>unsafe</c> / low-level memory APIs or overbroad <c>unsafe</c> modifiers.</summary>
    public const string UndocumentedUnsafeDiagnosticId = FerrousDiagnostics.UndocumentedUnsafe;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor ThrowingBclCallRule = new(
        id: ThrowingBclCallDiagnosticId,
        title: "Avoid throwing BCL calls in [NoThrow] or Result-returning methods",
        messageFormat: "calling '{0}' inside '{1}' may throw at runtime; help: use a non-throwing alternative such as '{2}'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor SwallowedExceptionRule = new(
        id: SwallowedExceptionDiagnosticId,
        title: "Avoid swallowing exceptions in catch blocks",
        messageFormat: "catch block swallows exceptions without handling, rethrowing, or returning an error; help: handle the failure explicitly, rethrow, or return 'Result.Err(...)'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor DefensiveStructCopyRule = new(
        id: DefensiveStructCopyDiagnosticId,
        title: "Hidden defensive struct copy on readonly reference",
        messageFormat: "calling non-readonly member '{0}' on readonly struct '{1}' creates a hidden defensive copy; help: mark '{0}' or '{1}' as 'readonly'",
        category: "Performance",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor AllocationInNoAllocRule = new(
        id: AllocationInNoAllocDiagnosticId,
        title: "Heap allocation or boxing inside [NoAlloc] method",
        messageFormat: "{0} allocates on the heap inside [NoAlloc] member '{1}'; help: use stack/span storage, generic constraints, or static lambdas to avoid allocations",
        category: "Performance",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor UncheckedArithmeticRule = new(
        id: UncheckedArithmeticDiagnosticId,
        title: "Unchecked integer arithmetic inside [Checked] scope",
        messageFormat: "unchecked integer '{0}' inside [Checked] scope '{1}' may silently overflow; help: wrap in 'checked(...)' or use 'CheckedMath.Checked*/Saturating*'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor LossyNumericCastRule = new(
        id: LossyNumericCastDiagnosticId,
        title: "Lossy or sign-changing numeric cast",
        messageFormat: "explicit cast from '{0}' to '{1}' may truncate or change sign; help: validate bounds or use 'checked(({1})...)'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor FloatEqualityOrHashKeyRule = new(
        id: FloatEqualityOrHashKeyDiagnosticId,
        title: "Avoid exact floating-point equality or float hash keys",
        messageFormat: "{0} relies on exact floating-point equality (NaN != NaN); help: compare with an epsilon tolerance or use an integer/decimal key",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor UndocumentedUnsafeRule = new(
        id: UndocumentedUnsafeDiagnosticId,
        title: "Undocumented or overbroad unsafe usage",
        messageFormat: "{0}; help: narrow to a minimal 'unsafe' block and add a '// SAFETY: ...' comment explaining why the invariants hold",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly HashSet<string> ThrowingLinqMethods = ["First", "Single", "Last", "ElementAt"];

    private static readonly HashSet<string> ThrowingConvertMethods =
    [
        "ToInt32", "ToInt64", "ToInt16", "ToByte", "ToUInt32", "ToUInt64",
        "ToDouble", "ToSingle", "ToDecimal", "ToBoolean", "ToDateTime",
    ];

    private static readonly HashSet<string> ParseableTypes =
    [
        "System.Int32", "System.Int64", "System.Int16", "System.Byte", "System.SByte",
        "System.UInt32", "System.UInt64", "System.UInt16", "System.Double", "System.Single",
        "System.Decimal", "System.Boolean", "System.Guid", "System.DateTime",
        "System.DateTimeOffset", "System.TimeSpan", "System.Enum",
    ];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [
        ThrowingBclCallRule,
        SwallowedExceptionRule,
        DefensiveStructCopyRule,
        AllocationInNoAllocRule,
        UncheckedArithmeticRule,
        LossyNumericCastRule,
        FloatEqualityOrHashKeyRule,
        UndocumentedUnsafeRule,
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

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            Compilation compilation = compilationContext.Compilation;
            INamedTypeSymbol? noThrowAttr = compilation.GetTypeByMetadataName("Ferrous.NoThrowAttribute");
            INamedTypeSymbol? noAllocAttr = compilation.GetTypeByMetadataName("Ferrous.NoAllocAttribute");
            INamedTypeSymbol? checkedAttr = compilation.GetTypeByMetadataName("Ferrous.CheckedAttribute");
            INamedTypeSymbol? resultType = compilation.GetTypeByMetadataName("Ferrous.Results.Result`2");

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeInvocation(opContext, noThrowAttr, noAllocAttr, resultType),
                OperationKind.Invocation);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzePropertyReference(opContext, noThrowAttr, resultType),
                OperationKind.PropertyReference);

            compilationContext.RegisterOperationAction(
                AnalyzeCatchClause,
                OperationKind.CatchClause);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeObjectCreation(opContext, noAllocAttr),
                OperationKind.ObjectCreation);

            compilationContext.RegisterOperationAction(
                opContext => AllocationAndCopyChecker.CheckNoAllocOperation(opContext, noAllocAttr, AllocationInNoAllocRule),
                OperationKind.ArrayCreation,
                OperationKind.CollectionExpression,
                OperationKind.AnonymousObjectCreation,
                OperationKind.TypeParameterObjectCreation,
                OperationKind.With,
                OperationKind.LocalFunction,
                OperationKind.AnonymousFunction,
                OperationKind.DelegateCreation,
                OperationKind.InterpolatedString,
                OperationKind.Loop,
                OperationKind.YieldReturn,
                OperationKind.YieldBreak);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeConversion(opContext, noAllocAttr),
                OperationKind.Conversion);

            compilationContext.RegisterOperationAction(
                opContext =>
                {
                    AllocationAndCopyChecker.CheckNoAllocOperation(opContext, noAllocAttr, AllocationInNoAllocRule);
                    NumericAndUnsafeChecker.AnalyzeBinary(opContext, checkedAttr, FloatEqualityOrHashKeyRule, UncheckedArithmeticRule);
                },
                OperationKind.Binary);

            compilationContext.RegisterOperationAction(
                opContext =>
                {
                    AllocationAndCopyChecker.CheckNoAllocOperation(opContext, noAllocAttr, AllocationInNoAllocRule);
                    NumericAndUnsafeChecker.AnalyzeCompoundAssignment(opContext, checkedAttr, UncheckedArithmeticRule);
                },
                OperationKind.CompoundAssignment);

            compilationContext.RegisterSymbolAction(
                symbolContext => AllocationAndCopyChecker.CheckNoAllocAsyncMethod(symbolContext, noAllocAttr, AllocationInNoAllocRule),
                SymbolKind.Method);

            compilationContext.RegisterSyntaxNodeAction(
                syntaxContext => NumericAndUnsafeChecker.AnalyzeUnsafeSyntax(syntaxContext, UndocumentedUnsafeRule),
                SyntaxKind.UnsafeStatement,
                SyntaxKind.ClassDeclaration,
                SyntaxKind.StructDeclaration,
                SyntaxKind.RecordDeclaration,
                SyntaxKind.MethodDeclaration);
        });
    }

    private static void AnalyzeInvocation(
        OperationAnalysisContext context,
        INamedTypeSymbol? noThrowAttr,
        INamedTypeSymbol? noAllocAttr,
        INamedTypeSymbol? resultType)
    {
        var invocation = (IInvocationOperation)context.Operation;
        IMethodSymbol method = invocation.TargetMethod;

        if (PedanticSymbolHelpers.IsInNoThrowOrResultMethod(context.ContainingSymbol, noThrowAttr, resultType))
        {
            CheckThrowingBclInvocation(context, invocation, method);
        }

        AllocationAndCopyChecker.CheckNoAllocOperation(context, noAllocAttr, AllocationInNoAllocRule);
        AllocationAndCopyChecker.CheckDefensiveCopyInvocation(context, invocation, DefensiveStructCopyRule);
        NumericAndUnsafeChecker.CheckUnsafeInteropInvocation(context, invocation, UndocumentedUnsafeRule);
    }

    private static void CheckThrowingBclInvocation(
        OperationAnalysisContext context,
        IInvocationOperation invocation,
        IMethodSymbol method)
    {
        string? containing = method.ContainingType is not null
            ? PedanticSymbolHelpers.GetFullMetadataName(method.ContainingType)
            : null;
        if (containing is null)
        {
            return;
        }

        if (method.Name == "Parse" && ParseableTypes.Contains(containing))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ThrowingBclCallRule,
                invocation.Syntax.GetLocation(),
                $"{method.ContainingType!.Name}.Parse()",
                $"{context.ContainingSymbol.Name}()",
                $"{method.ContainingType.Name}.TryParse(...)"));
        }
        else if (containing == "System.Linq.Enumerable" && ThrowingLinqMethods.Contains(method.Name))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ThrowingBclCallRule,
                invocation.Syntax.GetLocation(),
                $"Enumerable.{method.Name}()",
                $"{context.ContainingSymbol.Name}()",
                $"{method.Name}OrDefault(...)"));
        }
        else if (containing == "System.Convert" && ThrowingConvertMethods.Contains(method.Name))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ThrowingBclCallRule,
                invocation.Syntax.GetLocation(),
                $"Convert.{method.Name}()",
                $"{context.ContainingSymbol.Name}()",
                "TryParse(...)"));
        }
        else if (method.Name == "CopyTo"
            && method.ContainingType?.OriginalDefinition?.ToDisplayString() is "System.Span<T>" or "System.ReadOnlySpan<T>")
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ThrowingBclCallRule,
                invocation.Syntax.GetLocation(),
                $"{method.ContainingType.Name}.CopyTo()",
                $"{context.ContainingSymbol.Name}()",
                "TryCopyTo(...)"));
        }
    }

    private static void AnalyzePropertyReference(
        OperationAnalysisContext context,
        INamedTypeSymbol? noThrowAttr,
        INamedTypeSymbol? resultType)
    {
        var propRef = (IPropertyReferenceOperation)context.Operation;
        IPropertySymbol prop = propRef.Property;

        if (PedanticSymbolHelpers.IsInNoThrowOrResultMethod(context.ContainingSymbol, noThrowAttr, resultType))
        {
            string? origType = prop.ContainingType?.OriginalDefinition?.ToDisplayString();
            if (origType == "System.Nullable<T>" && prop.Name == "Value")
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ThrowingBclCallRule,
                    propRef.Syntax.GetLocation(),
                    "Nullable<T>.Value",
                    $"{context.ContainingSymbol.Name}()",
                    "pattern matching or 'GetValueOrDefault()'"));
            }
            else if (prop.IsIndexer
                && origType == "System.Collections.Generic.Dictionary<TKey, TValue>"
                && !(propRef.Parent is ISimpleAssignmentOperation assign && assign.Target == propRef))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ThrowingBclCallRule,
                    propRef.Syntax.GetLocation(),
                    "Dictionary[key]",
                    $"{context.ContainingSymbol.Name}()",
                    "TryGetValue(key, out var value)"));
            }
        }

        AllocationAndCopyChecker.CheckDefensiveCopyProperty(context, propRef, DefensiveStructCopyRule);
    }

    private static void AnalyzeCatchClause(OperationAnalysisContext context)
    {
        var catchClause = (ICatchClauseOperation)context.Operation;
        if (catchClause.Handler.Operations.Length != 0)
        {
            return;
        }

        if (IsFilteredCancellationCatch(catchClause)
            || FallsThroughToUnconditionalThrow(catchClause)
            || IsAllowedCommentedCatch(context, catchClause))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            SwallowedExceptionRule,
            catchClause.Syntax.GetLocation()));
    }

    private static bool IsFilteredCancellationCatch(ICatchClauseOperation catchClause)
    {
        if (catchClause.Filter is null || catchClause.ExceptionType is null)
        {
            return false;
        }

        bool isCancellationException = false;
        for (ITypeSymbol? cur = catchClause.ExceptionType; cur is not null; cur = cur.BaseType)
        {
            if (cur.ToDisplayString() == "System.OperationCanceledException")
            {
                isCancellationException = true;
                break;
            }
        }

        if (!isCancellationException)
        {
            return false;
        }

        foreach (IOperation op in catchClause.Filter.DescendantsAndSelf())
        {
            if (op.Type?.ToDisplayString() == "System.Threading.CancellationToken")
            {
                return true;
            }
        }

        return false;
    }

    private static bool FallsThroughToUnconditionalThrow(ICatchClauseOperation catchClause)
    {
        if (catchClause.Parent is not ITryOperation tryOp)
        {
            return false;
        }

        IOperation current = tryOp;
        while (current.Parent is not null)
        {
            if (current.Parent is IBlockOperation block)
            {
                ImmutableArray<IOperation> statements = block.Operations;
                int index = -1;
                for (int i = 0; i < statements.Length; i++)
                {
                    if (statements[i] == current)
                    {
                        index = i;
                        break;
                    }
                }

                if (index < 0)
                {
                    return false;
                }

                if (index < statements.Length - 1)
                {
                    return statements[index + 1] is IThrowOperation;
                }

                current = block;
            }
            else if (current.Parent is IConditionalOperation cond
                && (cond.WhenTrue == current || cond.WhenFalse == current))
            {
                current = cond;
            }
            else
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsAllowedCommentedCatch(OperationAnalysisContext context, ICatchClauseOperation catchClause)
    {
        AnalyzerConfigOptions treeOptions = context.Options.AnalyzerConfigOptionsProvider.GetOptions(catchClause.Syntax.SyntaxTree);
        bool allowed;
        if (treeOptions.TryGetValue("dotnet_diagnostic.FE0411.allow_commented", out string? val))
        {
            allowed = string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            allowed = context.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue("dotnet_diagnostic.FE0411.allow_commented", out string? globalVal)
                && string.Equals(globalVal, "true", StringComparison.OrdinalIgnoreCase);
        }

        if (!allowed)
        {
            return false;
        }

        foreach (SyntaxTrivia trivia in catchClause.Handler.Syntax.DescendantTrivia())
        {
            if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeObjectCreation(OperationAnalysisContext context, INamedTypeSymbol? noAllocAttr)
    {
        var creation = (IObjectCreationOperation)context.Operation;
        AllocationAndCopyChecker.CheckNoAllocOperation(context, noAllocAttr, AllocationInNoAllocRule);
        NumericAndUnsafeChecker.CheckFloatHashKeyCreation(context, creation, FloatEqualityOrHashKeyRule);
    }

    private static void AnalyzeConversion(OperationAnalysisContext context, INamedTypeSymbol? noAllocAttr)
    {
        var conv = (IConversionOperation)context.Operation;
        ITypeSymbol? source = conv.Operand.Type;
        ITypeSymbol? target = conv.Type;
        if (source is null || target is null)
        {
            return;
        }

        AllocationAndCopyChecker.CheckNoAllocOperation(context, noAllocAttr, AllocationInNoAllocRule);
        NumericAndUnsafeChecker.CheckLossyConversion(context, conv, source, target, LossyNumericCastRule);
    }
}
