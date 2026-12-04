using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0205</c>) that flags copying a <c>[MustUse]</c> disposable
/// guard struct (such as <c>AsyncMutexGuard&lt;T&gt;</c>, <c>AsyncReadGuard&lt;T&gt;</c>,
/// <c>AsyncWriteGuard&lt;T&gt;</c>, <c>MutexGuard&lt;T&gt;</c>, <c>ReadGuard&lt;T&gt;</c>,
/// <c>WriteGuard&lt;T&gt;</c>, <c>ScopeGuard</c>, or <c>RentedBuffer&lt;T&gt;</c>) by value.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class GuardStructCopyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// Diagnostic ID reported when a <c>[MustUse]</c> disposable guard struct is copied by value.
    /// </summary>
    public const string DiagnosticId = FerrousDiagnostics.GuardStructCopied;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Ownership-Analyzer";

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Do not copy [MustUse] disposable guard structs",
        messageFormat: "copying [MustUse] disposable guard struct '{0}' creates an independent copy that can double-dispose or release the resource prematurely; help: keep the guard in a single 'using' variable, pass its inner value, or pass it by 'in'/'ref' instead of by value",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Value-type RAII guards marked [MustUse] own a unique lock or resource lease. Copying them via assignment, by-value argument passing, 'with' expressions, or boxing creates independent copies that can double-dispose or invalidate the lease.",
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

        context.RegisterOperationAction(
            AnalyzeVariableInitializer,
            OperationKind.VariableInitializer);
        context.RegisterOperationAction(
            AnalyzeSimpleAssignment,
            OperationKind.SimpleAssignment);
        context.RegisterOperationAction(
            AnalyzeArgument,
            OperationKind.Argument);
        context.RegisterOperationAction(
            AnalyzeWithExpression,
            OperationKind.With);
        context.RegisterOperationAction(
            AnalyzeBoxingConversion,
            OperationKind.Conversion);
        context.RegisterOperationAction(
            AnalyzeTuple,
            OperationKind.Tuple);
    }

    private static void AnalyzeVariableInitializer(OperationAnalysisContext context)
    {
        var init = (IVariableInitializerOperation)context.Operation;
        ReportIfExistingGuardCopied(context, init.Value);
    }

    private static void AnalyzeSimpleAssignment(OperationAnalysisContext context)
    {
        var assignment = (ISimpleAssignmentOperation)context.Operation;

        // Discards (`_ = guard;`) do not create a live copy.
        if (assignment.Target is IDiscardOperation)
        {
            return;
        }

        // Assigning a local guard to an `out` parameter transfers ownership out (like `return guard;`).
        if (assignment.Target is IParameterReferenceOperation { Parameter.RefKind: RefKind.Out }
            && UnwrapParentheses(assignment.Value) is ILocalReferenceOperation)
        {
            return;
        }

        ReportIfExistingGuardCopied(context, assignment.Value);
    }

    private static void AnalyzeArgument(OperationAnalysisContext context)
    {
        var argument = (IArgumentOperation)context.Operation;
        if (argument.Parameter is not { RefKind: RefKind.None })
        {
            return;
        }

        IOperation value = UnwrapConversionAndParentheses(argument.Value);
        ReportIfExistingGuardCopied(context, value, argument.Value.Syntax.GetLocation());
    }

    private static void AnalyzeWithExpression(OperationAnalysisContext context)
    {
        var withOp = (IWithOperation)context.Operation;
        if (IsDisposableMustUseStruct(withOp.Type))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                withOp.Syntax.GetLocation(),
                withOp.Type!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        }
    }

    private static void AnalyzeBoxingConversion(OperationAnalysisContext context)
    {
        var conversion = (IConversionOperation)context.Operation;
        if (conversion.Parent is IArgumentOperation)
        {
            return;
        }

        if (conversion.Type is not { IsReferenceType: true })
        {
            return;
        }

        IOperation operand = UnwrapParentheses(conversion.Operand);
        if (IsExistingStorageReference(operand) && IsDisposableMustUseStruct(operand.Type))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                conversion.Syntax.GetLocation(),
                operand.Type!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        }
    }

    private static void AnalyzeTuple(OperationAnalysisContext context)
    {
        var tuple = (ITupleOperation)context.Operation;
        foreach (IOperation element in tuple.Elements)
        {
            ReportIfExistingGuardCopied(context, element);
        }
    }

    private static void ReportIfExistingGuardCopied(
        OperationAnalysisContext context,
        IOperation value,
        Location? locationOverride = null)
    {
        IOperation unwrapped = UnwrapParentheses(value);
        if (!IsExistingStorageReference(unwrapped) || !IsDisposableMustUseStruct(unwrapped.Type))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            Rule,
            locationOverride ?? unwrapped.Syntax.GetLocation(),
            unwrapped.Type!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static IOperation UnwrapParentheses(IOperation operation)
    {
        IOperation current = operation;
        while (current is IParenthesizedOperation paren)
        {
            current = paren.Operand;
        }

        return current;
    }

    private static IOperation UnwrapConversionAndParentheses(IOperation operation)
    {
        IOperation current = operation;
        while (true)
        {
            if (current is IParenthesizedOperation paren)
            {
                current = paren.Operand;
                continue;
            }

            if (current is IConversionOperation conversion)
            {
                current = conversion.Operand;
                continue;
            }

            return current;
        }
    }

    private static bool IsExistingStorageReference(IOperation operation)
    {
        return operation is ILocalReferenceOperation
            or IParameterReferenceOperation
            or IFieldReferenceOperation
            or IPropertyReferenceOperation
            or IArrayElementReferenceOperation;
    }

    private static bool IsDisposableMustUseStruct(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol { IsValueType: true, TypeKind: TypeKind.Struct } named)
        {
            return false;
        }

        if (!HasMustUseAttribute(named))
        {
            return false;
        }

        return IsDisposableStruct(named);
    }

    private static bool HasMustUseAttribute(INamedTypeSymbol type)
    {
        foreach (AttributeData attribute in type.GetAttributes())
        {
            string? name = attribute.AttributeClass?.Name;
            if (string.Equals(name, "MustUseAttribute", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDisposableStruct(INamedTypeSymbol type)
    {
        foreach (INamedTypeSymbol iface in type.AllInterfaces)
        {
            if ((iface.Name == "IDisposable" || iface.Name == "IAsyncDisposable")
                && iface.ContainingNamespace?.ToDisplayString() == "System")
            {
                return true;
            }
        }

        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IMethodSymbol
                {
                    DeclaredAccessibility: Accessibility.Public,
                    IsStatic: false,
                    Parameters.Length: 0,
                    Name: "Dispose" or "DisposeAsync",
                })
            {
                return true;
            }
        }

        return false;
    }
}
