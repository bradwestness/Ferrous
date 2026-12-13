using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Roslyn <see cref="IOperation"/> navigation, storage-reference classification, and expression
/// unwrapping helpers used by <see cref="GuardStructCopyAnalyzer"/>.
/// </summary>
internal static class GuardOperationInspector
{
    public static bool IsExistingStorageReference(IOperation operation)
    {
        IOperation unwrapped = UnwrapValueConversionsAndParentheses(operation);
        return unwrapped switch
        {
            ILocalReferenceOperation localRef => !localRef.IsDeclaration,
            IParameterReferenceOperation => true,
            IArrayElementReferenceOperation => true,
            IFieldReferenceOperation fieldRef => IsExistingFieldStorage(fieldRef),
            IPropertyReferenceOperation propRef => IsExistingPropertyStorage(propRef),
            IInvocationOperation invocation => IsRefReturningSymbol(invocation.TargetMethod),
            IInstanceReferenceOperation instanceRef => IsExistingInstanceReference(instanceRef),
            IImplicitIndexerReferenceOperation implicitIndexer => IsExistingImplicitIndexerStorage(implicitIndexer),
            IInlineArrayAccessOperation inlineAccess => IsExistingInlineArrayStorage(inlineAccess),
            IConditionalAccessInstanceOperation condInstance => IsExistingConditionalAccessInstance(condInstance),
            IConditionalOperation conditional => IsExistingStorageReference(conditional.WhenTrue)
                || (conditional.WhenFalse is not null && IsExistingStorageReference(conditional.WhenFalse)),
            ICoalesceOperation coalesce => IsExistingStorageReference(coalesce.Value)
                || IsExistingStorageReference(coalesce.WhenNull),
            ISwitchExpressionOperation switchExpr => AnySwitchArmIsExistingStorage(switchExpr),
            IConditionalAccessOperation condAccess => IsExistingStorageReference(condAccess.WhenNotNull),
            _ => false,
        };
    }

    public static bool CreatesTemporaryCopyForRefArgument(IOperation argumentValue)
    {
        return UnwrapParentheses(argumentValue) switch
        {
            IConversionOperation => true,
            IConditionalOperation { IsRef: false } => true,
            ICoalesceOperation => true,
            ISwitchExpressionOperation => true,
            IConditionalAccessOperation => true,
            _ => false,
        };
    }

    public static bool IsInsideArgumentConversionChain(IConversionOperation conversion)
    {
        IOperation? parent = conversion.Parent;
        while (parent is IParenthesizedOperation or IConversionOperation)
        {
            parent = parent.Parent;
        }

        return parent is IArgumentOperation;
    }

    public static bool IsDeconstructionTarget(ITupleOperation tuple)
    {
        IOperation current = tuple;
        while (current.Parent is ITupleOperation or IDeclarationExpressionOperation)
        {
            current = current.Parent;
        }

        return (current.Parent is IDeconstructionAssignmentOperation deconstruct
                && ReferenceEquals(deconstruct.Target, current))
            || (current.Parent is IForEachLoopOperation forEach
                && ReferenceEquals(forEach.LoopControlVariable, current));
    }

    public static bool TryFindExistingGuardSource(
        IOperation source,
        ITypeSymbol? narrowedType,
        out INamedTypeSymbol? guardType)
    {
        IOperation unwrapped = UnwrapGuardValueConversionsAndParentheses(source);
        switch (unwrapped)
        {
            case IConditionalOperation conditional:
                return TryFindExistingGuardSource(conditional.WhenTrue, narrowedType, out guardType)
                    || (conditional.WhenFalse is not null
                        && TryFindExistingGuardSource(conditional.WhenFalse, narrowedType, out guardType));

            case ICoalesceOperation coalesce:
                return TryFindExistingGuardSource(coalesce.Value, narrowedType, out guardType)
                    || TryFindExistingGuardSource(coalesce.WhenNull, narrowedType, out guardType);

            case ISwitchExpressionOperation switchExpr:
                foreach (ISwitchExpressionArmOperation arm in switchExpr.Arms)
                {
                    if (TryFindExistingGuardSource(arm.Value, narrowedType, out guardType))
                    {
                        return true;
                    }
                }

                guardType = null;
                return false;

            case IConditionalAccessOperation condAccess:
                return TryFindExistingGuardSource(condAccess.WhenNotNull, narrowedType, out guardType);
        }

        if (!IsExistingStorageReference(unwrapped))
        {
            guardType = null;
            return false;
        }

        return GuardStructClassifier.TryGetGuardStructType(unwrapped.Type, out guardType)
            || GuardStructClassifier.TryGetGuardStructType(narrowedType, out guardType);
    }

    public static IOperation UnwrapParentheses(IOperation operation)
    {
        IOperation current = operation;
        while (current is IParenthesizedOperation paren)
        {
            current = paren.Operand;
        }

        return current;
    }

    public static IOperation UnwrapGuardValueConversionsAndParentheses(IOperation operation)
    {
        IOperation current = operation;
        while (true)
        {
            if (current is IParenthesizedOperation paren)
            {
                current = paren.Operand;
                continue;
            }

            if (current is IConversionOperation conversion
                && GuardStructClassifier.TryGetGuardStructType(conversion.Type, out _))
            {
                current = conversion.Operand;
                continue;
            }

            return current;
        }
    }

    public static IOperation UnwrapConversionAndParentheses(IOperation operation)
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

    public static IOperation UnwrapValueConversionsAndParentheses(IOperation operation)
    {
        IOperation current = operation;
        while (true)
        {
            if (current is IParenthesizedOperation paren)
            {
                current = paren.Operand;
                continue;
            }

            if (current is IConversionOperation conversion
                && !conversion.Conversion.IsUserDefined
                && conversion.Type is { IsValueType: true }
                && conversion.Operand.Type is { IsValueType: true })
            {
                current = conversion.Operand;
                continue;
            }

            return current;
        }
    }

    private static bool IsExistingFieldStorage(IFieldReferenceOperation fieldRef)
    {
        if (fieldRef.Field.RefKind != RefKind.None
            || fieldRef.Instance is null
            || fieldRef.Instance.Type is not { IsValueType: true })
        {
            return true;
        }

        return IsExistingStorageReference(fieldRef.Instance);
    }

    private static bool IsExistingPropertyStorage(IPropertyReferenceOperation propRef)
    {
        if (propRef.Property.ReturnsByRef
            || propRef.Property.ReturnsByRefReadonly
            || propRef.Instance is null
            || propRef.Instance.Type is not { IsValueType: true })
        {
            return true;
        }

        return IsExistingStorageReference(propRef.Instance);
    }

    private static bool IsExistingConditionalAccessInstance(IConditionalAccessInstanceOperation instance)
    {
        IConditionalAccessOperation? condAccess = FindEnclosingConditionalAccess(instance);
        return condAccess is not null && IsExistingStorageReference(condAccess.Operation);
    }

    private static IConditionalAccessOperation? FindEnclosingConditionalAccess(IConditionalAccessInstanceOperation instance)
    {
        IOperation current = instance;
        while (current.Parent is not null)
        {
            if (current.Parent is IConditionalAccessOperation condAccess
                && ReferenceEquals(condAccess.WhenNotNull, current))
            {
                return condAccess;
            }

            current = current.Parent;
        }

        return null;
    }

    private static bool AnySwitchArmIsExistingStorage(ISwitchExpressionOperation switchExpr)
    {
        foreach (ISwitchExpressionArmOperation arm in switchExpr.Arms)
        {
            if (IsExistingStorageReference(arm.Value))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsRefReturningSymbol(ISymbol? symbol) => symbol switch
    {
        IPropertySymbol prop => prop.ReturnsByRef || prop.ReturnsByRefReadonly,
        IMethodSymbol method => method.ReturnsByRef || method.ReturnsByRefReadonly,
        _ => false,
    };

    private static bool IsExistingInstanceReference(IInstanceReferenceOperation instanceRef)
    {
        return instanceRef.ReferenceKind switch
        {
            InstanceReferenceKind.ContainingTypeInstance => true,
            InstanceReferenceKind.PatternInput => GuardPatternInspector.IsPatternInputReferenceExistingStorage(instanceRef),
            _ => false,
        };
    }

    private static bool IsExistingImplicitIndexerStorage(IImplicitIndexerReferenceOperation indexer)
    {
        if (IsRangeArgument(indexer.Argument))
        {
            return false;
        }

        if (IsRefReturningSymbol(indexer.IndexerSymbol)
            || indexer.Instance.Type is not { IsValueType: true })
        {
            return true;
        }

        return IsExistingStorageReference(indexer.Instance);
    }

    private static bool IsExistingInlineArrayStorage(IInlineArrayAccessOperation inlineAccess)
    {
        return !IsRangeArgument(inlineAccess.Argument)
            && IsExistingStorageReference(inlineAccess.Instance);
    }

    private static bool IsRangeArgument(IOperation argument)
    {
        return argument is IRangeOperation
            || (argument.Type is INamedTypeSymbol { Name: "Range" } rangeType
                && string.Equals(rangeType.ContainingNamespace?.ToDisplayString(), "System", StringComparison.Ordinal));
    }
}
