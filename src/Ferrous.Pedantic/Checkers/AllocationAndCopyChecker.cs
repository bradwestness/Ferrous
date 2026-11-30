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

    public static void CheckObjectAllocation(
        OperationAnalysisContext context,
        IObjectCreationOperation creation,
        INamedTypeSymbol? noAllocAttr,
        DiagnosticDescriptor allocationRule)
    {
        if (creation.Parent is not IAttributeOperation
            && creation.Type is { IsReferenceType: true }
            && PedanticSymbolHelpers.IsInAttributeScope(context.ContainingSymbol, noAllocAttr, checkContainingType: false))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                allocationRule,
                creation.Syntax.GetLocation(),
                $"allocating '{creation.Type.Name}'",
                context.ContainingSymbol.Name));
        }
    }

    public static void CheckArrayAllocation(
        OperationAnalysisContext context,
        INamedTypeSymbol? noAllocAttr,
        DiagnosticDescriptor allocationRule)
    {
        if (!PedanticSymbolHelpers.IsInAttributeScope(context.ContainingSymbol, noAllocAttr, checkContainingType: false))
        {
            return;
        }

        string kind = context.Operation.IsImplicit ? "implicit 'params' array creation" : "array allocation";
        context.ReportDiagnostic(Diagnostic.Create(
            allocationRule,
            context.Operation.Syntax.GetLocation(),
            kind,
            context.ContainingSymbol.Name));
    }

    public static void CheckBoxingConversion(
        OperationAnalysisContext context,
        IConversionOperation conv,
        ITypeSymbol source,
        ITypeSymbol target,
        INamedTypeSymbol? noAllocAttr,
        DiagnosticDescriptor allocationRule)
    {
        if (conv.GetConversion().IsBoxing
            && PedanticSymbolHelpers.IsInAttributeScope(context.ContainingSymbol, noAllocAttr, checkContainingType: false))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                allocationRule,
                conv.Syntax.GetLocation(),
                $"boxing value type '{source.Name}' to '{target.Name}'",
                context.ContainingSymbol.Name));
        }
    }

    public static void CheckCapturingClosure(
        OperationAnalysisContext context,
        INamedTypeSymbol? noAllocAttr,
        DiagnosticDescriptor allocationRule)
    {
        if (!PedanticSymbolHelpers.IsInAttributeScope(context.ContainingSymbol, noAllocAttr, checkContainingType: false))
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
                allocationRule,
                lambda.Syntax.GetLocation(),
                "capturing closure",
                context.ContainingSymbol.Name));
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
