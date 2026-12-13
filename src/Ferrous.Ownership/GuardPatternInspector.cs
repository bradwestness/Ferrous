using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Pattern-matching and deconstruction <see cref="IOperation"/> inspection helpers used by
/// <see cref="GuardStructCopyAnalyzer"/> to detect value copies of existing disposable guard structs.
/// </summary>
internal static class GuardPatternInspector
{
    public static bool TryFindExistingPatternGuard(IPatternOperation pattern, out INamedTypeSymbol? guardType)
    {
        IOperation current = pattern;
        while (current.Parent is IBinaryPatternOperation)
        {
            current = current.Parent;
        }

        switch (current.Parent)
        {
            case IPropertySubpatternOperation { Member: { } member }:
                return GuardOperationInspector.TryFindExistingGuardSource(member, pattern.NarrowedType, out guardType);

            case IRecursivePatternOperation:
            case IListPatternOperation:
                return TryFindSubpatternGuard(pattern, out guardType);

            case IIsPatternOperation isPattern:
                return GuardOperationInspector.TryFindExistingGuardSource(isPattern.Value, pattern.NarrowedType, out guardType);

            case IPatternCaseClauseOperation { Parent: ISwitchCaseOperation { Parent: ISwitchOperation switchOp } }:
                return GuardOperationInspector.TryFindExistingGuardSource(switchOp.Value, pattern.NarrowedType, out guardType);

            case ISwitchExpressionArmOperation { Parent: ISwitchExpressionOperation switchExpr }:
                return GuardOperationInspector.TryFindExistingGuardSource(switchExpr.Value, pattern.NarrowedType, out guardType);

            default:
                guardType = null;
                return false;
        }
    }

    public static bool IsPatternInputReferenceExistingStorage(IInstanceReferenceOperation instanceRef)
    {
        if (instanceRef.Type is { IsValueType: false })
        {
            return true;
        }

        IOperation? current = instanceRef.Parent;
        while (current is not null and not IPropertySubpatternOperation)
        {
            current = current.Parent;
        }

        return current is IPropertySubpatternOperation { Parent: IPatternOperation enclosingPattern }
            && IsPatternInputExistingStorage(enclosingPattern);
    }

    public static ITypeSymbol?[]? TryGetDeconstructElementTypes(ITypeSymbol? sourceType, int arity)
    {
        if (sourceType is not INamedTypeSymbol namedType)
        {
            return null;
        }

        if (namedType.IsTupleType && namedType.TupleElements.Length == arity)
        {
            var tupleTypes = new ITypeSymbol?[arity];
            for (int i = 0; i < arity; i++)
            {
                tupleTypes[i] = namedType.TupleElements[i].Type;
            }

            return tupleTypes;
        }

        return TryGetDeconstructMethodParameterTypes(namedType, arity);
    }

    private static bool TryFindSubpatternGuard(IPatternOperation pattern, out INamedTypeSymbol? guardType)
    {
        if (!GuardStructClassifier.TryGetGuardStructType(pattern.InputType, out guardType)
            && !GuardStructClassifier.TryGetGuardStructType(pattern.NarrowedType, out guardType))
        {
            return false;
        }

        if (IsPatternInputExistingStorage(pattern))
        {
            return true;
        }

        guardType = null;
        return false;
    }

    private static bool IsPatternInputExistingStorage(IPatternOperation pattern)
    {
        IOperation current = pattern;
        while (current.Parent is not null)
        {
            switch (current.Parent)
            {
                case IBinaryPatternOperation:
                case INegatedPatternOperation:
                    current = current.Parent;
                    continue;

                case IPropertySubpatternOperation propSub when ReferenceEquals(propSub.Pattern, current):
                    return propSub.Member is not null && GuardOperationInspector.IsExistingStorageReference(propSub.Member);

                case IRecursivePatternOperation recPattern:
                    if (IsReferenceTypedPattern(recPattern))
                    {
                        return true;
                    }

                    current = recPattern;
                    continue;

                case IListPatternOperation listPattern:
                    if (GuardOperationInspector.IsRefReturningSymbol(listPattern.IndexerSymbol)
                        || IsReferenceTypedPattern(listPattern))
                    {
                        return true;
                    }

                    current = listPattern;
                    continue;

                case ISlicePatternOperation slicePattern:
                    if (slicePattern.InputType is { IsValueType: false })
                    {
                        return true;
                    }

                    current = slicePattern;
                    continue;

                case IIsPatternOperation isPattern:
                    return IsRootValueExistingStorage(isPattern.Value);

                case IPatternCaseClauseOperation { Parent: ISwitchCaseOperation { Parent: ISwitchOperation switchOp } }:
                    return IsRootValueExistingStorage(switchOp.Value);

                case ISwitchExpressionArmOperation { Parent: ISwitchExpressionOperation switchExpr }:
                    return IsRootValueExistingStorage(switchExpr.Value);

                default:
                    return false;
            }
        }

        return false;
    }

    private static bool IsReferenceTypedPattern(IPatternOperation pattern)
    {
        return pattern.InputType is { IsValueType: false }
            || pattern.NarrowedType is { IsValueType: false };
    }

    private static bool IsRootValueExistingStorage(IOperation rootValue)
    {
        IOperation unwrapped = GuardOperationInspector.UnwrapValueConversionsAndParentheses(rootValue);
        return unwrapped.Type is { IsValueType: false }
            || GuardOperationInspector.IsExistingStorageReference(unwrapped);
    }

    private static ITypeSymbol?[]? TryGetDeconstructMethodParameterTypes(INamedTypeSymbol namedType, int arity)
    {
        IMethodSymbol? matched = null;
        for (INamedTypeSymbol? type = namedType; type is not null; type = type.BaseType)
        {
            foreach (ISymbol member in type.GetMembers(WellKnownMemberNames.DeconstructMethodName))
            {
                if (member is not IMethodSymbol { IsStatic: false } method
                    || !IsMatchingDeconstructMethod(method, arity))
                {
                    continue;
                }

                if (matched is not null)
                {
                    return null;
                }

                matched = method;
            }

            if (matched is not null)
            {
                break;
            }
        }

        if (matched is null)
        {
            return null;
        }

        var paramTypes = new ITypeSymbol?[arity];
        for (int i = 0; i < arity; i++)
        {
            paramTypes[i] = matched.Parameters[i].Type;
        }

        return paramTypes;
    }

    private static bool IsMatchingDeconstructMethod(IMethodSymbol method, int arity)
    {
        if (method.Parameters.Length != arity)
        {
            return false;
        }

        foreach (IParameterSymbol parameter in method.Parameters)
        {
            if (parameter.RefKind != RefKind.Out)
            {
                return false;
            }
        }

        return true;
    }
}
