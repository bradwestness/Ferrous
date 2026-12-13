using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Semantic type classification and callable-scoped ownership transfer predicates shared by
/// <see cref="GuardStructCopyAnalyzer"/> for detecting disposable guard struct value copies.
/// </summary>
internal static class GuardStructClassifier
{
    public static bool TryGetGuardStructType(ITypeSymbol? type, out INamedTypeSymbol? guardType)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable)
        {
            type = nullable.TypeArguments[0];
        }

        if (IsDisposableMustUseStruct(type))
        {
            guardType = (INamedTypeSymbol)type!;
            return true;
        }

        guardType = null;
        return false;
    }

    public static ISymbol GetEnclosingCallableSymbol(OperationAnalysisContext context, IOperation operation)
    {
        for (IOperation? current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation anon)
            {
                return anon.Symbol;
            }

            if (current is ILocalFunctionOperation localFunc)
            {
                return localFunc.Symbol;
            }
        }

        return context.ContainingSymbol;
    }

    public static bool IsRefReturn(OperationAnalysisContext context, IReturnOperation returnOp)
    {
        return GetEnclosingCallableSymbol(context, returnOp) switch
        {
            IMethodSymbol method => method.ReturnsByRef || method.ReturnsByRefReadonly,
            IPropertySymbol prop => prop.ReturnsByRef || prop.ReturnsByRefReadonly,
            _ => false,
        };
    }

    public static bool IsOwnedMovableLocal(
        OperationAnalysisContext context,
        IOperation operation,
        IOperation value)
    {
        if (value is not ILocalReferenceOperation { IsDeclaration: false, Local: { RefKind: RefKind.None, IsUsing: false } local })
        {
            return false;
        }

        ISymbol enclosingCallable = GetEnclosingCallableSymbol(context, operation);
        if (!IsDeclaredInCallable(local, enclosingCallable))
        {
            return false;
        }

        return !IsEnclosedInUsingStatementForSymbol(operation, local);
    }

    public static bool IsOwnedMovableParameter(
        OperationAnalysisContext context,
        IOperation operation,
        IOperation value)
    {
        if (value is not IParameterReferenceOperation { Parameter: { RefKind: RefKind.None } parameter })
        {
            return false;
        }

        ISymbol enclosingCallable = GetEnclosingCallableSymbol(context, operation);
        if (!IsDeclaredInCallable(parameter, enclosingCallable))
        {
            return false;
        }

        return !IsEnclosedInUsingStatementForSymbol(operation, parameter);
    }

    private static bool IsDeclaredInCallable(ISymbol symbol, ISymbol enclosingCallable)
    {
        if (SymbolEqualityComparer.Default.Equals(symbol.ContainingSymbol, enclosingCallable))
        {
            return true;
        }

        return enclosingCallable is IMethodSymbol { AssociatedSymbol: IPropertySymbol associatedProp }
            && SymbolEqualityComparer.Default.Equals(symbol.ContainingSymbol, associatedProp);
    }

    private static bool IsEnclosedInUsingStatementForSymbol(IOperation operation, ISymbol symbol)
    {
        for (IOperation? current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is IUsingOperation usingOp
                && UsingResourcesContainsSymbol(usingOp.Resources, symbol))
            {
                return true;
            }
        }

        return false;
    }

    private static bool UsingResourcesContainsSymbol(IOperation resource, ISymbol symbol)
    {
        IOperation unwrapped = GuardOperationInspector.UnwrapConversionAndParentheses(resource);
        switch (unwrapped)
        {
            case ILocalReferenceOperation localRef:
                return SymbolEqualityComparer.Default.Equals(localRef.Local, symbol);

            case IParameterReferenceOperation paramRef:
                return SymbolEqualityComparer.Default.Equals(paramRef.Parameter, symbol);

            case IConditionalOperation conditional:
                return UsingResourcesContainsSymbol(conditional.WhenTrue, symbol)
                    || (conditional.WhenFalse is not null
                        && UsingResourcesContainsSymbol(conditional.WhenFalse, symbol));

            case ICoalesceOperation coalesce:
                return UsingResourcesContainsSymbol(coalesce.Value, symbol)
                    || UsingResourcesContainsSymbol(coalesce.WhenNull, symbol);

            case ISwitchExpressionOperation switchExpr:
                foreach (ISwitchExpressionArmOperation arm in switchExpr.Arms)
                {
                    if (UsingResourcesContainsSymbol(arm.Value, symbol))
                    {
                        return true;
                    }
                }

                return false;

            case IConditionalAccessOperation condAccess:
                return UsingResourcesContainsSymbol(condAccess.WhenNotNull, symbol);

            default:
                return false;
        }
    }

    private static bool IsDisposableMustUseStruct(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol { IsValueType: true, TypeKind: TypeKind.Struct } named)
        {
            return false;
        }

        if (IsKnownBclGuardStruct(named))
        {
            return true;
        }

        if (!HasMustUseAttribute(named))
        {
            return false;
        }

        return IsDisposableStruct(named);
    }

    private static bool IsKnownBclGuardStruct(INamedTypeSymbol type)
    {
        if (type.ContainingType is not null)
        {
            return type.Name == "Scope"
                && type.ContainingType is { Name: "Lock", ContainingType: null }
                && string.Equals(type.ContainingNamespace?.ToDisplayString(), "System.Threading", StringComparison.Ordinal);
        }

        if (type.Name == "MemoryHandle")
        {
            return string.Equals(type.ContainingNamespace?.ToDisplayString(), "System.Buffers", StringComparison.Ordinal);
        }

        if (type.Name == "AsyncFlowControl")
        {
            return string.Equals(type.ContainingNamespace?.ToDisplayString(), "System.Threading", StringComparison.Ordinal);
        }

        return false;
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
