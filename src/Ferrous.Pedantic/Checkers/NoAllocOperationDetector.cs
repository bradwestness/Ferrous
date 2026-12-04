using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

internal static class NoAllocOperationDetector
{
    private static readonly HashSet<string> AllocatingStringMethods =
    [
        "Split", "Format", "Join", "Concat", "Replace", "Substring",
        "Trim", "TrimStart", "TrimEnd", "ToLower", "ToLowerInvariant",
        "ToUpper", "ToUpperInvariant", "PadLeft", "PadRight", "Insert",
        "Remove", "Create",
    ];

    private static readonly HashSet<string> AllocatingTaskMethods =
    [
        "FromResult", "FromException", "FromCanceled", "Run",
        "WhenAll", "WhenAny", "Delay",
    ];

    private static readonly HashSet<string> MaterializationMethods =
    [
        "ToArray", "ToList", "ToDictionary", "ToHashSet",
    ];

    public static bool TryDescribeAllocation(IOperation operation, out string description)
    {
        if (IsInsideExemptColdContext(operation))
        {
            description = string.Empty;
            return false;
        }

        switch (operation)
        {
            case IObjectCreationOperation creation:
                return TryDescribeObjectCreation(creation, out description);

            case IArrayCreationOperation arrayCreation:
                description = arrayCreation.IsImplicit ? "implicit 'params' array creation" : "array allocation";
                return true;

            case ICollectionExpressionOperation collectionExpr:
                return TryDescribeCollectionExpression(collectionExpr, out description);

            case IConversionOperation conversion:
                return TryDescribeBoxing(conversion, out description);

            case IAnonymousFunctionOperation lambda:
                return TryDescribeClosure(lambda, out description);

            case IDelegateCreationOperation delegateCreation:
                return TryDescribeDelegateCreation(delegateCreation, out description);

            case IInterpolatedStringOperation interpolated:
                return TryDescribeInterpolatedString(interpolated, out description);

            case IBinaryOperation binary:
                return TryDescribeStringConcat(binary, out description);

            case ICompoundAssignmentOperation compound:
                return TryDescribeStringCompoundConcat(compound, out description);

            case IForEachLoopOperation forEach:
                return TryDescribeForEach(forEach, out description);

            case IReturnOperation { Kind: OperationKind.YieldReturn or OperationKind.YieldBreak }:
                description = "iterator state machine";
                return true;

            case IInvocationOperation invocation:
                return TryDescribeInvocation(invocation, out description);

            default:
                description = string.Empty;
                return false;
        }
    }

    public static bool TryDescribeAsyncMethodAllocation(IMethodSymbol method, out string description)
    {
        if (!method.IsAsync)
        {
            description = string.Empty;
            return false;
        }

        if (method.ReturnsVoid)
        {
            description = "async 'void' method";
            return true;
        }

        if (method.ReturnType is INamedTypeSymbol returnType)
        {
            string fullName = PedanticSymbolHelpers.GetFullMetadataName(returnType);
            if (fullName is "System.Threading.Tasks.Task" or "System.Threading.Tasks.Task`1")
            {
                description = $"async '{returnType.Name}' method";
                return true;
            }

            if (fullName is "System.Threading.Tasks.ValueTask" or "System.Threading.Tasks.ValueTask`1"
                && !HasPoolingValueTaskBuilder(method))
            {
                description = "unpooled async 'ValueTask' method (missing [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))])";
                return true;
            }
        }

        description = string.Empty;
        return false;
    }

    private static bool TryDescribeObjectCreation(IObjectCreationOperation creation, out string description)
    {
        if (creation.Parent is not IAttributeOperation && creation.Type is { IsReferenceType: true })
        {
            description = $"allocating '{creation.Type.Name}'";
            return true;
        }

        description = string.Empty;
        return false;
    }

    private static bool TryDescribeCollectionExpression(ICollectionExpressionOperation expr, out string description)
    {
        if (expr.Elements.Length > 0 && expr.Type is { IsReferenceType: true })
        {
            description = $"collection expression allocating '{expr.Type.Name}'";
            return true;
        }

        description = string.Empty;
        return false;
    }

    private static bool TryDescribeBoxing(IConversionOperation conversion, out string description)
    {
        if (conversion.GetConversion().IsBoxing
            && conversion.Operand.Type is { } source
            && conversion.Type is { } target)
        {
            description = $"boxing value type '{source.Name}' to '{target.Name}'";
            return true;
        }

        description = string.Empty;
        return false;
    }

    private static bool TryDescribeClosure(IAnonymousFunctionOperation lambda, out string description)
    {
        if (lambda.SemanticModel is { } model)
        {
            DataFlowAnalysis? flow = model.AnalyzeDataFlow(lambda.Syntax);
            if (flow is { Succeeded: true } && flow.CapturedInside.Length > 0)
            {
                description = "capturing closure";
                return true;
            }
        }

        description = string.Empty;
        return false;
    }

    private static bool TryDescribeDelegateCreation(IDelegateCreationOperation creation, out string description)
    {
        if (creation.Target is IMethodReferenceOperation { Method.IsStatic: false } methodRef)
        {
            description = $"instance method group delegate '{methodRef.Method.Name}'";
            return true;
        }

        description = string.Empty;
        return false;
    }

    private static bool TryDescribeInterpolatedString(IInterpolatedStringOperation interpolated, out string description)
    {
        if (!interpolated.ConstantValue.HasValue
            && interpolated.Parent is not IInterpolatedStringHandlerCreationOperation)
        {
            description = "string interpolation";
            return true;
        }

        description = string.Empty;
        return false;
    }

    private static bool TryDescribeStringConcat(IBinaryOperation binary, out string description)
    {
        if (binary.OperatorKind == BinaryOperatorKind.Add
            && binary.Type?.SpecialType == SpecialType.System_String
            && !binary.ConstantValue.HasValue)
        {
            description = "string concatenation";
            return true;
        }

        description = string.Empty;
        return false;
    }

    private static bool TryDescribeStringCompoundConcat(ICompoundAssignmentOperation compound, out string description)
    {
        if (compound.OperatorKind == BinaryOperatorKind.Add
            && compound.Type?.SpecialType == SpecialType.System_String)
        {
            description = "string concatenation";
            return true;
        }

        description = string.Empty;
        return false;
    }

    private static bool TryDescribeForEach(IForEachLoopOperation forEach, out string description)
    {
        IOperation collection = forEach.Collection;
        while (collection is IConversionOperation { IsImplicit: true } conv)
        {
            collection = conv.Operand;
        }

        ITypeSymbol? collectionType = collection.Type;
        if (collectionType is null or IArrayTypeSymbol
            || collectionType.SpecialType == SpecialType.System_String)
        {
            description = string.Empty;
            return false;
        }

        if (collectionType.TypeKind == TypeKind.Interface)
        {
            description = $"interface foreach over '{collectionType.Name}'";
            return true;
        }

        ITypeSymbol? enumeratorReturn = FindGetEnumeratorReturnType(collectionType);
        if (enumeratorReturn is { IsReferenceType: true })
        {
            description = $"foreach allocating enumerator '{enumeratorReturn.Name}'";
            return true;
        }

        description = string.Empty;
        return false;
    }

    private static ITypeSymbol? FindGetEnumeratorReturnType(ITypeSymbol type)
    {
        ITypeSymbol? current = type;
        while (current is not null)
        {
            foreach (ISymbol member in current.GetMembers("GetEnumerator"))
            {
                if (member is IMethodSymbol { Parameters.Length: 0, DeclaredAccessibility: Accessibility.Public } method)
                {
                    return method.ReturnType;
                }
            }

            current = current.BaseType;
        }

        return null;
    }

    private static bool TryDescribeInvocation(IInvocationOperation invocation, out string description)
    {
        IMethodSymbol method = invocation.TargetMethod;
        if (method.ContainingType is not { } containingType)
        {
            description = string.Empty;
            return false;
        }

        string fullTypeName = PedanticSymbolHelpers.GetFullMetadataName(containingType);
        if (fullTypeName is "System.Linq.Enumerable" or "System.Linq.Queryable")
        {
            description = $"LINQ call '{containingType.Name}.{method.Name}()'";
            return true;
        }

        if (containingType.SpecialType == SpecialType.System_String
            && AllocatingStringMethods.Contains(method.Name))
        {
            description = $"allocating call 'string.{method.Name}()'";
            return true;
        }

        if (fullTypeName == "System.Threading.Tasks.Task"
            && AllocatingTaskMethods.Contains(method.Name))
        {
            description = $"allocating call 'Task.{method.Name}()'";
            return true;
        }

        if (IsMaterializationCall(method))
        {
            description = $"allocating call '{method.Name}()'";
            return true;
        }

        if (method.Name == "ToString"
            && method.ReturnType.SpecialType == SpecialType.System_String
            && containingType.SpecialType != SpecialType.System_String)
        {
            description = $"allocating call '{containingType.Name}.ToString()'";
            return true;
        }

        description = string.Empty;
        return false;
    }

    private static bool IsMaterializationCall(IMethodSymbol method)
    {
        if (!MaterializationMethods.Contains(method.Name))
        {
            return false;
        }

        return method.Name is "ToDictionary" or "ToHashSet" || method.Parameters.Length == 0;
    }

    public static bool IsExemptColdCallee(IMethodSymbol method)
    {
        return HasAttributeByMetadataName(method, "System.Diagnostics.ConditionalAttribute")
            || HasAttributeByMetadataName(method, "System.Diagnostics.CodeAnalysis.DoesNotReturnAttribute");
    }

    private static bool IsInsideExemptColdContext(IOperation operation)
    {
        IOperation? current = operation.Parent;
        while (current is not null)
        {
            if (current is IThrowOperation)
            {
                return true;
            }

            if (current is IInvocationOperation inv && IsExemptColdCallee(inv.TargetMethod))
            {
                return true;
            }

            current = current.Parent;
        }

        return false;
    }

    private static bool HasAttributeByMetadataName(IMethodSymbol method, string metadataName)
    {
        foreach (AttributeData attr in method.GetAttributes())
        {
            if (attr.AttributeClass is { } attrClass
                && PedanticSymbolHelpers.GetFullMetadataName(attrClass) == metadataName)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPoolingValueTaskBuilder(IMethodSymbol method)
    {
        foreach (AttributeData attr in method.GetAttributes())
        {
            if (attr.AttributeClass is not { } attrClass
                || PedanticSymbolHelpers.GetFullMetadataName(attrClass) != "System.Runtime.CompilerServices.AsyncMethodBuilderAttribute"
                || attr.ConstructorArguments.Length == 0)
            {
                continue;
            }

            if (attr.ConstructorArguments[0].Value is INamedTypeSymbol builderType)
            {
                string builderName = PedanticSymbolHelpers.GetFullMetadataName(builderType);
                if (builderName is "System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder"
                    or "System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder`1")
                {
                    return true;
                }
            }
        }

        return false;
    }
}
