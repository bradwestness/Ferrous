using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Pedantic.Checkers;

/// <summary>
/// Determines whether an in-compilation <c>IDisposable</c>/<c>IAsyncDisposable</c> type has
/// exclusively no-op <c>Dispose</c>/<c>DisposeAsync</c> implementations and owns no disposable fields.
/// </summary>
internal static class NoopDisposeChecker
{
    public static bool IsNoopDisposableType(
        ITypeSymbol? createdType,
        INamedTypeSymbol? iDisposable,
        INamedTypeSymbol? iAsyncDisposable,
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        if (createdType is not INamedTypeSymbol concreteType
            || !SymbolEqualityComparer.Default.Equals(concreteType.ContainingAssembly, compilation.Assembly))
        {
            return false;
        }

        if (!AreInterfaceDisposeImplementationsNoop(concreteType, iDisposable, iAsyncDisposable, compilation, cancellationToken))
        {
            return false;
        }

        bool inheritsDbDataReader = false;
        for (INamedTypeSymbol? cur = concreteType; cur is not null; cur = cur.BaseType)
        {
            if (cur.SpecialType == SpecialType.System_Object)
            {
                break;
            }

            if (cur.ToDisplayString() == "System.Data.Common.DbDataReader")
            {
                inheritsDbDataReader = true;
                break;
            }

            // If an external base class implements IDisposable/IAsyncDisposable (e.g., FileStream),
            // assume it owns real resources.
            if (!SymbolEqualityComparer.Default.Equals(cur.ContainingAssembly, compilation.Assembly))
            {
                return false;
            }

            if (HasDisposableInstanceField(cur, iDisposable, iAsyncDisposable))
            {
                return false;
            }

            if (!AreDisposeMethodsNoop(cur, checkClose: false, cancellationToken))
            {
                return false;
            }
        }

        if (inheritsDbDataReader)
        {
            for (INamedTypeSymbol? cur = concreteType;
                cur is not null && cur.ToDisplayString() != "System.Data.Common.DbDataReader";
                cur = cur.BaseType)
            {
                if (!AreDisposeMethodsNoop(cur, checkClose: true, cancellationToken))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool AreInterfaceDisposeImplementationsNoop(
        INamedTypeSymbol concreteType,
        INamedTypeSymbol? iDisposable,
        INamedTypeSymbol? iAsyncDisposable,
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        if (!CheckInterfaceMemberImpl(concreteType, iDisposable, "Dispose", compilation, cancellationToken))
        {
            return false;
        }

        if (!CheckInterfaceMemberImpl(concreteType, iAsyncDisposable, "DisposeAsync", compilation, cancellationToken))
        {
            return false;
        }

        return true;
    }

    private static bool CheckInterfaceMemberImpl(
        INamedTypeSymbol concreteType,
        INamedTypeSymbol? iface,
        string methodName,
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        if (iface is null || !ImplementsInterface(concreteType, iface))
        {
            return true;
        }

        ISymbol? ifaceMember = iface.GetMembers(methodName).FirstOrDefault();
        if (ifaceMember is null)
        {
            return false;
        }

        ISymbol? impl = concreteType.FindImplementationForInterfaceMember(ifaceMember);
        if (impl is not IMethodSymbol implMethod)
        {
            return false;
        }

        // Default interface method (DIM) on an interface — treat conservatively as non-noop.
        if (implMethod.ContainingType?.TypeKind == TypeKind.Interface)
        {
            return false;
        }

        // Allow DbDataReader's inherited Dispose/DisposeAsync (checked via Close/Dispose(bool) above).
        if (implMethod.ContainingType?.ToDisplayString() == "System.Data.Common.DbDataReader")
        {
            return true;
        }

        if (!SymbolEqualityComparer.Default.Equals(implMethod.ContainingAssembly, compilation.Assembly))
        {
            return false;
        }

        return IsMethodBodyNoop(implMethod, cancellationToken);
    }

    private static bool HasDisposableInstanceField(
        INamedTypeSymbol type,
        INamedTypeSymbol? iDisposable,
        INamedTypeSymbol? iAsyncDisposable)
    {
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: false, IsConst: false } field)
            {
                if ((iDisposable is not null && ImplementsInterface(field.Type, iDisposable))
                    || (iAsyncDisposable is not null && ImplementsInterface(field.Type, iAsyncDisposable)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool AreDisposeMethodsNoop(
        INamedTypeSymbol type,
        bool checkClose,
        CancellationToken cancellationToken)
    {
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is not IMethodSymbol method || method.IsStatic || method.IsImplicitlyDeclared)
            {
                continue;
            }

            bool isDispose = method.Name is "Dispose" or "DisposeAsync"
                || (checkClose && method.Name == "Close")
                || method.ExplicitInterfaceImplementations.Any(static e => e.Name is "Dispose" or "DisposeAsync");
            if (!isDispose)
            {
                continue;
            }

            if (!IsMethodBodyNoop(method, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsMethodBodyNoop(IMethodSymbol method, CancellationToken cancellationToken)
    {
        if (method.DeclaringSyntaxReferences.Length == 0)
        {
            return false;
        }

        bool isAsync = method.Name == "DisposeAsync"
            || method.ExplicitInterfaceImplementations.Any(static e => e.Name == "DisposeAsync");

        foreach (SyntaxReference syntaxRef in method.DeclaringSyntaxReferences)
        {
            SyntaxNode syntax = syntaxRef.GetSyntax(cancellationToken);
            if (syntax is not MethodDeclarationSyntax methodDecl)
            {
                return false;
            }

            if (methodDecl.Body is not null)
            {
                if (!IsBlockNoop(methodDecl.Body, isAsync))
                {
                    return false;
                }
            }
            else if (methodDecl.ExpressionBody is not null)
            {
                if (!IsExpressionNoop(methodDecl.ExpressionBody.Expression, isAsync))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsBlockNoop(BlockSyntax body, bool isAsync)
    {
        if (body.Statements.Count == 0)
        {
            return true;
        }

        if (isAsync
            && body.Statements.Count == 1
            && body.Statements[0] is ReturnStatementSyntax { Expression: { } expr }
            && IsCompletedValueTaskExpression(expr))
        {
            return true;
        }

        return false;
    }

    private static bool IsExpressionNoop(ExpressionSyntax expr, bool isAsync)
    {
        return isAsync && IsCompletedValueTaskExpression(expr);
    }

    private static bool IsCompletedValueTaskExpression(ExpressionSyntax expr)
    {
        string text = expr.ToString().Trim();
        return text is "default"
            or "default(ValueTask)"
            or "default(System.Threading.Tasks.ValueTask)"
            or "ValueTask.CompletedTask"
            or "System.Threading.Tasks.ValueTask.CompletedTask"
            or "new ValueTask()"
            or "new()";
    }

    private static bool ImplementsInterface(ITypeSymbol type, INamedTypeSymbol iface)
    {
        if (SymbolEqualityComparer.Default.Equals(type, iface))
        {
            return true;
        }

        foreach (INamedTypeSymbol implemented in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(implemented, iface))
            {
                return true;
            }
        }

        return false;
    }
}
