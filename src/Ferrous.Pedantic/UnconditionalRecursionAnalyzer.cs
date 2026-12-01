using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0436</c>, inspired by <c>clippy::unconditional_recursion</c>)
/// flagging methods and property accessors that unconditionally call themselves on every execution path.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UnconditionalRecursionAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for unconditional infinite self-recursion.</summary>
    public const string DiagnosticId = FerrousDiagnostics.UnconditionalRecursion;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor UnconditionalRecursionRule = new(
        id: DiagnosticId,
        title: "Function or property unconditionally recurses without a base case",
        messageFormat: "'{0}' unconditionally calls itself and will cause a StackOverflowException; help: add a termination condition or reference the backing field instead",
        category: "Reliability",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UnconditionalRecursionRule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterOperationBlockAction(AnalyzeOperationBlock);
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context)
    {
        if (context.OwningSymbol is not IMethodSymbol method)
        {
            return;
        }

        foreach (IOperation block in context.OperationBlocks)
        {
            if (FindUnconditionalSelfCall(block, method) is { } location)
            {
                string displayName = method.AssociatedSymbol is IPropertySymbol prop
                    ? prop.Name
                    : $"{method.Name}()";
                context.ReportDiagnostic(Diagnostic.Create(UnconditionalRecursionRule, location, displayName));
                return;
            }
        }
    }

    private static Location? FindUnconditionalSelfCall(IOperation operation, IMethodSymbol owner)
    {
        switch (operation)
        {
            // Conditional / branching / deferred constructs can prevent recursion on some paths.
            case IConditionalOperation
                or ISwitchOperation
                or ISwitchExpressionOperation
                or ILoopOperation
                or ITryOperation
                or IAnonymousFunctionOperation
                or ILocalFunctionOperation
                or ICoalesceOperation:
                return null;

            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } bin:
                // Only left operand executes unconditionally.
                return FindUnconditionalSelfCall(bin.LeftOperand, owner);

            case IInvocationOperation inv when IsSelfInvocation(inv, owner):
                return inv.Syntax.GetLocation();

            case IPropertyReferenceOperation propRef when IsSelfPropertyAccess(propRef, owner):
                return propRef.Syntax.GetLocation();
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            if (FindUnconditionalSelfCall(child, owner) is { } found)
            {
                return found;
            }

            // If a prior statement in a block exits unconditionally (return/throw), subsequent statements are unreachable.
            if (operation is IBlockOperation && child is IReturnOperation or IThrowOperation)
            {
                return null;
            }
        }

        return null;
    }

    private static bool IsSelfInvocation(IInvocationOperation inv, IMethodSymbol owner)
    {
        if (!SymbolEqualityComparer.Default.Equals(inv.TargetMethod.OriginalDefinition, owner.OriginalDefinition))
        {
            return false;
        }

        return owner.IsStatic || inv.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };
    }

    private static bool IsSelfPropertyAccess(IPropertyReferenceOperation propRef, IMethodSymbol owner)
    {
        if (owner.AssociatedSymbol is not IPropertySymbol ownerProp
            || !SymbolEqualityComparer.Default.Equals(propRef.Property.OriginalDefinition, ownerProp.OriginalDefinition))
        {
            return false;
        }

        bool isSameInstance = owner.IsStatic
            || propRef.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };
        if (!isSameInstance)
        {
            return false;
        }

        bool isWriteTarget = propRef.Parent is IAssignmentOperation assign && ReferenceEquals(assign.Target, propRef);
        return (owner.MethodKind == MethodKind.PropertyGet && !isWriteTarget)
            || (owner.MethodKind == MethodKind.PropertySet && isWriteTarget);
    }
}
