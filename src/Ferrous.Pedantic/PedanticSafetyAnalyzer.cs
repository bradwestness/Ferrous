using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
    public const string ThrowingBclCallDiagnosticId = "FE0410";

    /// <summary>Diagnostic ID for empty or swallowed <c>catch</c> blocks.</summary>
    public const string SwallowedExceptionDiagnosticId = "FE0411";

    /// <summary>Diagnostic ID for hidden defensive struct copies on <c>readonly</c> fields or <c>in</c> parameters.</summary>
    public const string DefensiveStructCopyDiagnosticId = "FE0412";

    /// <summary>Diagnostic ID for heap allocations or boxing inside <c>[NoAlloc]</c> methods.</summary>
    public const string AllocationInNoAllocDiagnosticId = "FE0413";

    /// <summary>Diagnostic ID for unchecked integer arithmetic inside <c>[Checked]</c> scopes.</summary>
    public const string UncheckedArithmeticDiagnosticId = "FE0414";

    /// <summary>Diagnostic ID for lossy or sign-changing explicit numeric casts.</summary>
    public const string LossyNumericCastDiagnosticId = "FE0415";

    /// <summary>Diagnostic ID for direct floating-point equality comparisons or float hash keys.</summary>
    public const string FloatEqualityOrHashKeyDiagnosticId = "FE0416";

    /// <summary>Diagnostic ID for undocumented <c>unsafe</c> / low-level memory APIs or overbroad <c>unsafe</c> modifiers.</summary>
    public const string UndocumentedUnsafeDiagnosticId = "FE0417";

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

    private static readonly HashSet<string> UnsafeInteropTypes =
    [
        "System.Runtime.CompilerServices.Unsafe",
        "System.Runtime.InteropServices.MemoryMarshal",
        "System.Runtime.InteropServices.Marshal",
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
                opContext => AnalyzeInvocation(opContext, noThrowAttr, resultType),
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
                opContext => AnalyzeArrayCreation(opContext, noAllocAttr),
                OperationKind.ArrayCreation);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeConversion(opContext, noAllocAttr),
                OperationKind.Conversion);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeAnonymousFunction(opContext, noAllocAttr),
                OperationKind.AnonymousFunction);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeBinary(opContext, checkedAttr),
                OperationKind.Binary);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeCompoundAssignment(opContext, checkedAttr),
                OperationKind.CompoundAssignment);

            compilationContext.RegisterSyntaxNodeAction(
                AnalyzeUnsafeSyntax,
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
        INamedTypeSymbol? resultType)
    {
        var invocation = (IInvocationOperation)context.Operation;
        IMethodSymbol method = invocation.TargetMethod;

        // FE0410: Curated throwing BCL calls inside [NoThrow] or Result-returning methods
        if (IsInNoThrowOrResultMethod(context.ContainingSymbol, noThrowAttr, resultType))
        {
            string? containing = method.ContainingType is not null ? GetFullMetadataName(method.ContainingType) : null;
            if (containing is not null)
            {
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
            }
        }

        // FE0412: Defensive struct copy on readonly field / in parameter / ref readonly local
        if (!method.IsStatic && !method.IsReadOnly && invocation.Instance is not null
            && IsReadOnlyNonReadOnlyStruct(invocation.Instance, out ITypeSymbol? structType))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DefensiveStructCopyRule,
                invocation.Syntax.GetLocation(),
                $"{method.Name}()",
                structType!.Name));
        }

        // FE0417: Undocumented Unsafe / MemoryMarshal / Marshal call
        string? interopType = method.ContainingType?.ToDisplayString();
        if (interopType is not null && UnsafeInteropTypes.Contains(interopType) && !HasSafetyComment(invocation.Syntax))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                UndocumentedUnsafeRule,
                invocation.Syntax.GetLocation(),
                $"low-level memory call '{method.ContainingType!.Name}.{method.Name}()' is missing a '// SAFETY:' comment"));
        }
    }

    private static void AnalyzePropertyReference(
        OperationAnalysisContext context,
        INamedTypeSymbol? noThrowAttr,
        INamedTypeSymbol? resultType)
    {
        var propRef = (IPropertyReferenceOperation)context.Operation;
        IPropertySymbol prop = propRef.Property;

        // FE0410: Nullable<T>.Value and Dictionary<K, V>[key] inside [NoThrow] or Result-returning methods
        if (IsInNoThrowOrResultMethod(context.ContainingSymbol, noThrowAttr, resultType))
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

        // FE0412: Defensive copy on non-readonly property getter
        if (!prop.IsStatic && prop.GetMethod is { IsReadOnly: false } && propRef.Instance is not null
            && IsReadOnlyNonReadOnlyStruct(propRef.Instance, out ITypeSymbol? structType))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DefensiveStructCopyRule,
                propRef.Syntax.GetLocation(),
                prop.Name,
                structType!.Name));
        }
    }

    private static void AnalyzeCatchClause(OperationAnalysisContext context)
    {
        var catchClause = (ICatchClauseOperation)context.Operation;
        if (catchClause.Handler.Operations.Length == 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                SwallowedExceptionRule,
                catchClause.Syntax.GetLocation()));
        }
    }

    private static void AnalyzeObjectCreation(OperationAnalysisContext context, INamedTypeSymbol? noAllocAttr)
    {
        var creation = (IObjectCreationOperation)context.Operation;

        // FE0413: Heap object allocation inside [NoAlloc] (ignore attribute metadata constructors)
        if (creation.Parent is not IAttributeOperation
            && creation.Type is { IsReferenceType: true }
            && IsInAttributeScope(context.ContainingSymbol, noAllocAttr, checkContainingType: false))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                AllocationInNoAllocRule,
                creation.Syntax.GetLocation(),
                $"allocating '{creation.Type.Name}'",
                context.ContainingSymbol.Name));
        }

        // FE0416: Floating-point key in Dictionary / HashSet / ConcurrentDictionary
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
                        FloatEqualityOrHashKeyRule,
                        creation.Syntax.GetLocation(),
                        $"using '{named.TypeArguments[0].Name}' as a key in '{named.Name}'"));
                }
            }
        }
    }

    private static void AnalyzeArrayCreation(OperationAnalysisContext context, INamedTypeSymbol? noAllocAttr)
    {
        if (!IsInAttributeScope(context.ContainingSymbol, noAllocAttr, checkContainingType: false))
        {
            return;
        }

        string kind = context.Operation.IsImplicit ? "implicit 'params' array creation" : "array allocation";
        context.ReportDiagnostic(Diagnostic.Create(
            AllocationInNoAllocRule,
            context.Operation.Syntax.GetLocation(),
            kind,
            context.ContainingSymbol.Name));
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

        // FE0413: Struct boxing inside [NoAlloc]
        if (conv.GetConversion().IsBoxing
            && IsInAttributeScope(context.ContainingSymbol, noAllocAttr, checkContainingType: false))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                AllocationInNoAllocRule,
                conv.Syntax.GetLocation(),
                $"boxing value type '{source.Name}' to '{target.Name}'",
                context.ContainingSymbol.Name));
        }

        // FE0415: Explicit unchecked lossy or sign-changing numeric cast
        if (!conv.IsImplicit && !conv.IsChecked && !conv.Operand.ConstantValue.HasValue
            && IsLossyOrSignChangingCast(source.SpecialType, target.SpecialType))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                LossyNumericCastRule,
                conv.Syntax.GetLocation(),
                source.Name,
                target.Name));
        }
    }

    private static void AnalyzeAnonymousFunction(OperationAnalysisContext context, INamedTypeSymbol? noAllocAttr)
    {
        if (!IsInAttributeScope(context.ContainingSymbol, noAllocAttr, checkContainingType: false))
        {
            return;
        }

        var lambda = (IAnonymousFunctionOperation)context.Operation;
        if (lambda.SemanticModel is null)
        {
            return;
        }

        DataFlowAnalysis? flow = lambda.SemanticModel.AnalyzeDataFlow(lambda.Syntax);
        if (flow is { Succeeded: true } && flow.CapturedInside.Length > 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                AllocationInNoAllocRule,
                lambda.Syntax.GetLocation(),
                "capturing closure",
                context.ContainingSymbol.Name));
        }
    }

    private static void AnalyzeBinary(OperationAnalysisContext context, INamedTypeSymbol? checkedAttr)
    {
        var binary = (IBinaryOperation)context.Operation;

        // FE0416: Floating-point == / !=
        if (binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals
            && (IsFloatType(binary.LeftOperand.Type) || IsFloatType(binary.RightOperand.Type)))
        {
            string op = binary.OperatorKind == BinaryOperatorKind.Equals ? "==" : "!=";
            context.ReportDiagnostic(Diagnostic.Create(
                FloatEqualityOrHashKeyRule,
                binary.Syntax.GetLocation(),
                $"direct floating-point '{op}' comparison"));
            return;
        }

        // FE0414: Unchecked integer arithmetic inside [Checked] scope
        if (!binary.IsChecked
            && binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply
            && IsIntegralType(binary.Type)
            && IsInAttributeScope(context.ContainingSymbol, checkedAttr, checkContainingType: true))
        {
            string op = binary.OperatorKind switch
            {
                BinaryOperatorKind.Add => "+",
                BinaryOperatorKind.Subtract => "-",
                _ => "*",
            };
            context.ReportDiagnostic(Diagnostic.Create(
                UncheckedArithmeticRule,
                binary.Syntax.GetLocation(),
                op,
                context.ContainingSymbol.Name));
        }
    }

    private static void AnalyzeCompoundAssignment(OperationAnalysisContext context, INamedTypeSymbol? checkedAttr)
    {
        var compound = (ICompoundAssignmentOperation)context.Operation;
        if (!compound.IsChecked
            && compound.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply
            && IsIntegralType(compound.Type)
            && IsInAttributeScope(context.ContainingSymbol, checkedAttr, checkContainingType: true))
        {
            string op = compound.OperatorKind switch
            {
                BinaryOperatorKind.Add => "+=",
                BinaryOperatorKind.Subtract => "-=",
                _ => "*=",
            };
            context.ReportDiagnostic(Diagnostic.Create(
                UncheckedArithmeticRule,
                compound.Syntax.GetLocation(),
                op,
                context.ContainingSymbol.Name));
        }
    }

    private static void AnalyzeUnsafeSyntax(SyntaxNodeAnalysisContext context)
    {
        if (context.Node is UnsafeStatementSyntax unsafeStmt)
        {
            if (!HasSafetyComment(unsafeStmt))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    UndocumentedUnsafeRule,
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
                    UndocumentedUnsafeRule,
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

    private static bool IsReadOnlyNonReadOnlyStruct(IOperation instance, out ITypeSymbol? structType)
    {
        structType = instance.Type;
        if (structType is null || !structType.IsValueType || structType.IsReadOnly || structType.TypeKind != TypeKind.Struct)
        {
            return false;
        }

        return instance switch
        {
            IFieldReferenceOperation field => field.Field.IsReadOnly,
            IParameterReferenceOperation param => param.Parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter,
            ILocalReferenceOperation local => local.Local.RefKind == RefKind.RefReadOnly,
            _ => false,
        };
    }

    private static bool IsInNoThrowOrResultMethod(
        ISymbol containingSymbol,
        INamedTypeSymbol? noThrowAttr,
        INamedTypeSymbol? resultType)
    {
        if (containingSymbol is not IMethodSymbol method)
        {
            return false;
        }

        if (noThrowAttr is not null && HasAttribute(method, noThrowAttr))
        {
            return true;
        }

        return resultType is not null
            && method.ReturnType is INamedTypeSymbol ret
            && SymbolEqualityComparer.Default.Equals(ret.OriginalDefinition, resultType);
    }

    private static bool IsInAttributeScope(ISymbol symbol, INamedTypeSymbol? attr, bool checkContainingType)
    {
        if (attr is null)
        {
            return false;
        }

        if (HasAttribute(symbol, attr))
        {
            return true;
        }

        if (symbol is IMethodSymbol { AssociatedSymbol: { } associated } && HasAttribute(associated, attr))
        {
            return true;
        }

        return checkContainingType && symbol.ContainingType is not null && HasAttribute(symbol.ContainingType, attr);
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

    private static string GetFullMetadataName(INamedTypeSymbol symbol)
    {
        INamespaceSymbol? ns = symbol.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace)
        {
            return symbol.MetadataName;
        }

        return ns.ToDisplayString() + "." + symbol.MetadataName;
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
}
