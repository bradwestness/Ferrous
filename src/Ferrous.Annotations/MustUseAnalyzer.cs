using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Annotations;

/// <summary>
/// Roslyn diagnostic analyzer that warns when a value annotated with <c>[MustUse]</c>
/// (via its method, constructor, or return type) is discarded in an expression statement.
/// Equivalent to Rust's <c>#[must_use]</c> lint.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MustUseAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// Diagnostic ID reported when a <c>[MustUse]</c> value is ignored.
    /// </summary>
    public const string DiagnosticId = FerrousDiagnostics.MustUseValueDiscarded;

    private const string MustUseAttributeMetadataName = "Ferrous.MustUseAttribute";
    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/MustUse-Analyzer";

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Return value must be used",
        messageFormat: "unused value of '{0}' that must be used{1}; help: assign it to a variable or explicitly discard it with '_ = ...'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Values produced by methods, constructors, or types annotated with [MustUse] should be inspected, assigned, or explicitly discarded with '_ = ...'.",
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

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
            INamedTypeSymbol? mustUseAttr = compilationContext.Compilation.GetTypeByMetadataName(MustUseAttributeMetadataName);
            if (mustUseAttr is null)
            {
                return;
            }

            INamedTypeSymbol? taskOfT = compilationContext.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1");
            INamedTypeSymbol? valueTaskOfT = compilationContext.Compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1");

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeExpressionStatement(opContext, mustUseAttr, taskOfT, valueTaskOfT),
                OperationKind.ExpressionStatement);
        });
    }

    private static void AnalyzeExpressionStatement(
        OperationAnalysisContext context,
        INamedTypeSymbol mustUseAttr,
        INamedTypeSymbol? taskOfT,
        INamedTypeSymbol? valueTaskOfT)
    {
        var statement = (IExpressionStatementOperation)context.Operation;
        IOperation expr = UnwrapConversions(statement.Operation);

        // Explicit discard (`_ = Foo();`) is an ISimpleAssignmentOperation targeting IDiscardOperation,
        // so it will not match invocation/object-creation/await directly and is treated as intentional opt-out.
        if (expr is IAwaitOperation awaitOp)
        {
            IOperation awaited = UnwrapConversions(awaitOp.Operation);
            if (TryGetMustUseReason(awaited, mustUseAttr, taskOfT, valueTaskOfT, unwrapTaskReturn: true, out string targetName, out string? reason))
            {
                ReportDiagnostic(context, statement, targetName, reason);
            }

            return;
        }

        if (TryGetMustUseReason(expr, mustUseAttr, taskOfT, valueTaskOfT, unwrapTaskReturn: false, out string name, out string? attrReason))
        {
            ReportDiagnostic(context, statement, name, attrReason);
        }
    }

    private static bool TryGetMustUseReason(
        IOperation expr,
        INamedTypeSymbol mustUseAttr,
        INamedTypeSymbol? taskOfT,
        INamedTypeSymbol? valueTaskOfT,
        bool unwrapTaskReturn,
        out string targetName,
        out string? reason)
    {
        switch (expr)
        {
            case IInvocationOperation invocation:
                if (TryGetAttributeReason(invocation.TargetMethod, mustUseAttr, out reason))
                {
                    targetName = invocation.TargetMethod.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                    return true;
                }

                ITypeSymbol? returnType = invocation.TargetMethod.ReturnType;
                if (unwrapTaskReturn)
                {
                    returnType = UnwrapTaskType(returnType, taskOfT, valueTaskOfT);
                }

                if (returnType is not null && TryGetAttributeReason(returnType, mustUseAttr, out reason))
                {
                    targetName = returnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                    return true;
                }

                break;

            case IObjectCreationOperation creation:
                if (creation.Constructor is not null && TryGetAttributeReason(creation.Constructor, mustUseAttr, out reason))
                {
                    targetName = creation.Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "constructor";
                    return true;
                }

                if (creation.Type is not null && TryGetAttributeReason(creation.Type, mustUseAttr, out reason))
                {
                    targetName = creation.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                    return true;
                }

                break;
        }

        targetName = string.Empty;
        reason = null;
        return false;
    }

    private static ITypeSymbol? UnwrapTaskType(
        ITypeSymbol? type,
        INamedTypeSymbol? taskOfT,
        INamedTypeSymbol? valueTaskOfT)
    {
        if (type is INamedTypeSymbol named && named.IsGenericType)
        {
            INamedTypeSymbol original = named.OriginalDefinition;
            if (SymbolEqualityComparer.Default.Equals(original, taskOfT) ||
                SymbolEqualityComparer.Default.Equals(original, valueTaskOfT))
            {
                return named.TypeArguments[0];
            }
        }

        return type;
    }

    private static bool TryGetAttributeReason(ISymbol symbol, INamedTypeSymbol mustUseAttr, out string? reason)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, mustUseAttr))
            {
                reason = attr.ConstructorArguments.Length == 1 && attr.ConstructorArguments[0].Value is string msg && !string.IsNullOrWhiteSpace(msg)
                    ? msg
                    : null;
                return true;
            }
        }

        reason = null;
        return false;
    }

    private static IOperation UnwrapConversions(IOperation operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

    private static void ReportDiagnostic(OperationAnalysisContext context, IExpressionStatementOperation statement, string targetName, string? reason)
    {
        string suffix = string.IsNullOrWhiteSpace(reason) ? string.Empty : $" (note: {reason})";
        context.ReportDiagnostic(Diagnostic.Create(Rule, statement.Syntax.GetLocation(), targetName, suffix));
    }
}
