using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

internal static class AllocationAndCopyChecker
{
    public static void CheckDefensiveCopyInvocation(
        OperationAnalysisContext context,
        IInvocationOperation invocation,
        DiagnosticDescriptor defensiveCopyRule)
    {
        IMethodSymbol method = invocation.TargetMethod;
        if (!method.IsStatic && !method.IsReadOnly && invocation.Instance is not null
            && IsReadOnlyNonReadOnlyStruct(invocation.Instance, out ITypeSymbol? structType))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                defensiveCopyRule,
                invocation.Syntax.GetLocation(),
                $"{method.Name}()",
                structType!.Name));
        }
    }

    public static void CheckDefensiveCopyProperty(
        OperationAnalysisContext context,
        IPropertyReferenceOperation propRef,
        DiagnosticDescriptor defensiveCopyRule)
    {
        IPropertySymbol prop = propRef.Property;
        if (!prop.IsStatic && prop.GetMethod is { IsReadOnly: false } && propRef.Instance is not null
            && IsReadOnlyNonReadOnlyStruct(propRef.Instance, out ITypeSymbol? structType))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                defensiveCopyRule,
                propRef.Syntax.GetLocation(),
                prop.Name,
                structType!.Name));
        }
    }

    public static void CheckNoAllocOperation(
        OperationAnalysisContext context,
        INamedTypeSymbol? noAllocAttr,
        DiagnosticDescriptor allocationRule)
    {
        if (!PedanticSymbolHelpers.IsInAttributeScope(context.ContainingSymbol, noAllocAttr, checkContainingType: false))
        {
            return;
        }

        if (NoAllocOperationDetector.TryDescribeAllocation(context.Operation, out string description))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                allocationRule,
                context.Operation.Syntax.GetLocation(),
                description,
                context.ContainingSymbol.Name));
        }
    }

    public static void CheckNoAllocAsyncMethod(
        SymbolAnalysisContext context,
        INamedTypeSymbol? noAllocAttr,
        DiagnosticDescriptor allocationRule)
    {
        if (context.Symbol is not IMethodSymbol method
            || !PedanticSymbolHelpers.IsInAttributeScope(method, noAllocAttr, checkContainingType: false))
        {
            return;
        }

        if (NoAllocOperationDetector.TryDescribeAsyncMethodAllocation(method, out string description)
            && method.Locations.Length > 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                allocationRule,
                method.Locations[0],
                description,
                method.Name));
        }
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
}
