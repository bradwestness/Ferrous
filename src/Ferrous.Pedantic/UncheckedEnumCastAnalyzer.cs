using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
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
            var fieldWrites = new ConcurrentDictionary<IFieldSymbol, FieldWriteSummary>(SymbolEqualityComparer.Default);
            var pendingCasts = new ConcurrentBag<PendingEnumCast>();

            compilationContext.RegisterOperationBlockAction(blockContext =>
            {
                foreach (IOperation root in blockContext.OperationBlocks)
                {
                    CollectPrivateFieldWrites(root, fieldWrites);
                }
            });

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeConversion(opContext, flagsAttr, pendingCasts),
                OperationKind.Conversion);

            compilationContext.RegisterCompilationEndAction(endContext =>
            {
                foreach (PendingEnumCast cast in pendingCasts)
                {
                    if (IsBackingFieldSafe(cast.BackingField, cast.EnumType, fieldWrites))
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

        if (conv.Operand.Type is null || !IsIntegralType(conv.Operand.Type))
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

        IFieldSymbol? backingField = TryGetPrivateBackingField(conv.Operand);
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

    private static void CollectPrivateFieldWrites(
        IOperation root,
        ConcurrentDictionary<IFieldSymbol, FieldWriteSummary> fieldWrites)
    {
        foreach (IOperation op in root.DescendantsAndSelf())
        {
            switch (op)
            {
                case IFieldInitializerOperation fieldInit:
                    foreach (IFieldSymbol field in fieldInit.InitializedFields)
                    {
                        if (IsTrackablePrivateIntegralField(field))
                        {
                            FieldWriteSummary summary = fieldWrites.GetOrAdd(field, static _ => new FieldWriteSummary());
                            summary.RecordInitializer(ExtractCastSourceEnum(fieldInit.Value));
                        }
                    }

                    break;

                case ISimpleAssignmentOperation assign when assign.Target is IFieldReferenceOperation fieldRef
                    && IsTrackablePrivateIntegralField(fieldRef.Field):
                    fieldWrites.GetOrAdd(fieldRef.Field, static _ => new FieldWriteSummary())
                        .RecordWrite(ExtractCastSourceEnum(assign.Value));
                    break;

                case ICompoundAssignmentOperation compound when compound.Target is IFieldReferenceOperation fieldRef
                    && IsTrackablePrivateIntegralField(fieldRef.Field):
                    fieldWrites.GetOrAdd(fieldRef.Field, static _ => new FieldWriteSummary()).MarkInvalid();
                    break;

                case IIncrementOrDecrementOperation incDec when incDec.Target is IFieldReferenceOperation fieldRef
                    && IsTrackablePrivateIntegralField(fieldRef.Field):
                    fieldWrites.GetOrAdd(fieldRef.Field, static _ => new FieldWriteSummary()).MarkInvalid();
                    break;

                case IArgumentOperation arg when arg.Parameter is { RefKind: RefKind.Ref or RefKind.Out }
                    && arg.Value is IFieldReferenceOperation fieldRef
                    && IsTrackablePrivateIntegralField(fieldRef.Field):
                    RecordRefArgumentUsage(arg, fieldRef.Field, fieldWrites);
                    break;
            }
        }
    }

    private static void RecordRefArgumentUsage(
        IArgumentOperation arg,
        IFieldSymbol field,
        ConcurrentDictionary<IFieldSymbol, FieldWriteSummary> fieldWrites)
    {
        if (arg.Parent is not IInvocationOperation inv)
        {
            fieldWrites.GetOrAdd(field, static _ => new FieldWriteSummary()).MarkInvalid();
            return;
        }

        string? containing = inv.TargetMethod.ContainingType?.ToDisplayString();
        if (containing == "System.Threading.Volatile" && inv.TargetMethod.Name == "Read")
        {
            return;
        }

        if (((containing == "System.Threading.Volatile" && inv.TargetMethod.Name == "Write")
                || (containing == "System.Threading.Interlocked" && inv.TargetMethod.Name is "Exchange" or "CompareExchange"))
            && inv.Arguments.Length >= 2)
        {
            fieldWrites.GetOrAdd(field, static _ => new FieldWriteSummary())
                .RecordWrite(ExtractCastSourceEnum(inv.Arguments[1].Value));
            return;
        }

        fieldWrites.GetOrAdd(field, static _ => new FieldWriteSummary()).MarkInvalid();
    }

    private static bool IsBackingFieldSafe(
        IFieldSymbol field,
        INamedTypeSymbol enumType,
        ConcurrentDictionary<IFieldSymbol, FieldWriteSummary> fieldWrites)
    {
        if (!fieldWrites.TryGetValue(field, out FieldWriteSummary? summary))
        {
            return HasZeroEnumMember(enumType);
        }

        return summary.IsSafeFor(enumType);
    }

    private static IFieldSymbol? TryGetPrivateBackingField(IOperation operand)
    {
        IOperation current = operand;
        while (current is IConversionOperation c)
        {
            current = c.Operand;
        }

        if (current is IFieldReferenceOperation fieldRef)
        {
            return IsTrackablePrivateIntegralField(fieldRef.Field) ? fieldRef.Field : null;
        }

        if (current is IInvocationOperation inv && inv.Arguments.Length >= 1)
        {
            string? containing = inv.TargetMethod.ContainingType?.ToDisplayString();
            string name = inv.TargetMethod.Name;
            if (((containing == "System.Threading.Volatile" && name == "Read")
                    || (containing == "System.Threading.Interlocked" && name is "Exchange" or "CompareExchange"))
                && inv.Arguments[0].Value is IFieldReferenceOperation argField
                && IsTrackablePrivateIntegralField(argField.Field))
            {
                return argField.Field;
            }
        }

        return null;
    }

    private static bool IsTrackablePrivateIntegralField(IFieldSymbol field)
        => field is { DeclaredAccessibility: Accessibility.Private, IsConst: false }
            && IsIntegralType(field.Type);

    private static INamedTypeSymbol? ExtractCastSourceEnum(IOperation operation)
    {
        IOperation current = operation;
        while (current is IConversionOperation conv)
        {
            if (conv.Operand.Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
            {
                return enumType;
            }

            current = conv.Operand;
        }

        return null;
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

    private static bool IsIntegralType(ITypeSymbol type)
    {
        return type.SpecialType is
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

    private static bool HasZeroEnumMember(INamedTypeSymbol enumType)
    {
        foreach (ISymbol member in enumType.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: true, HasConstantValue: true, ConstantValue: { } val })
            {
                try
                {
                    if (Convert.ToInt64(val, CultureInfo.InvariantCulture) == 0)
                    {
                        return true;
                    }
                }
                catch (OverflowException)
                {
                    // Ignore ulong values exceeding Int64.MaxValue.
                }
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

    private sealed class FieldWriteSummary
    {
        private readonly object _gate = new();
        private bool _hasInvalidWrite;
        private bool _hasInitializer;
        private INamedTypeSymbol? _writtenEnum;

        public void RecordInitializer(INamedTypeSymbol? sourceEnum)
        {
            lock (_gate)
            {
                _hasInitializer = true;
                RecordEnumLocked(sourceEnum);
            }
        }

        public void RecordWrite(INamedTypeSymbol? sourceEnum)
        {
            lock (_gate)
            {
                RecordEnumLocked(sourceEnum);
            }
        }

        public void MarkInvalid()
        {
            lock (_gate)
            {
                _hasInvalidWrite = true;
            }
        }

        public bool IsSafeFor(INamedTypeSymbol targetEnum)
        {
            lock (_gate)
            {
                if (_hasInvalidWrite)
                {
                    return false;
                }

                if (!_hasInitializer && !HasZeroEnumMember(targetEnum))
                {
                    return false;
                }

                return _writtenEnum is null || SymbolEqualityComparer.Default.Equals(_writtenEnum, targetEnum);
            }
        }

        private void RecordEnumLocked(INamedTypeSymbol? sourceEnum)
        {
            if (sourceEnum is null)
            {
                _hasInvalidWrite = true;
                return;
            }

            if (_writtenEnum is null)
            {
                _writtenEnum = sourceEnum;
            }
            else if (!SymbolEqualityComparer.Default.Equals(_writtenEnum, sourceEnum))
            {
                _hasInvalidWrite = true;
            }
        }
    }
}
