using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

/// <summary>
/// Same-compilation interprocedural body inspection helpers for <c>FE0418</c>, <c>FE0419</c>, and <c>FE0439</c>.
/// </summary>
internal static class InterproceduralHelper
{
    public static IOperation? TryGetSameCompilationBody(
        IMethodSymbol method,
        Compilation compilation,
        CancellationToken ct)
    {
        IMethodSymbol orig = method.OriginalDefinition;
        if (!SymbolEqualityComparer.Default.Equals(orig.ContainingAssembly, compilation.Assembly)
            || orig.DeclaringSyntaxReferences.Length == 0)
        {
            return null;
        }

        SyntaxNode syntax = orig.DeclaringSyntaxReferences[0].GetSyntax(ct);
        SyntaxNode? bodySyntax = syntax switch
        {
            BaseMethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody,
            LocalFunctionStatementSyntax lf => (SyntaxNode?)lf.Body ?? lf.ExpressionBody,
            _ => null,
        };

        if (bodySyntax is null)
        {
            return null;
        }

        SemanticModel model = compilation.GetSemanticModel(syntax.SyntaxTree);
        return model.GetOperation(bodySyntax, ct);
    }

    public static bool CalleeDisposesOrStoresParameter(
        IMethodSymbol callee,
        int paramOrdinal,
        Compilation compilation,
        CancellationToken ct)
    {
        IMethodSymbol orig = callee.OriginalDefinition;
        if (paramOrdinal < 0 || paramOrdinal >= orig.Parameters.Length)
        {
            return false;
        }

        IOperation? body = TryGetSameCompilationBody(orig, compilation, ct);
        if (body is null)
        {
            return false;
        }

        IParameterSymbol param = orig.Parameters[paramOrdinal];
        foreach (IOperation op in body.DescendantsAndSelf())
        {
            if (op is IInvocationOperation inv)
            {
                if (inv.Instance is not null
                    && inv.TargetMethod.Name is "Dispose" or "DisposeAsync" or "Close"
                    && ReferencesParameter(inv.Instance, param))
                {
                    return true;
                }

                if (inv.Instance is IFieldReferenceOperation or IPropertyReferenceOperation
                    && inv.TargetMethod.Name is "Add" or "TryAdd" or "AddOrUpdate" or "GetOrAdd" or "Enqueue" or "Push")
                {
                    foreach (IArgumentOperation arg in inv.Arguments)
                    {
                        if (ReferencesParameter(arg.Value, param))
                        {
                            return true;
                        }
                    }
                }
            }
            else if (op is ISimpleAssignmentOperation assign
                && assign.Target is IFieldReferenceOperation or IPropertyReferenceOperation
                && ReferencesParameter(assign.Value, param))
            {
                return true;
            }
            else if (op is IUsingOperation usingOp
                && usingOp.Resources is not null
                && ReferencesParameter(usingOp.Resources, param))
            {
                return true;
            }
        }

        return false;
    }

    public static bool CalleeReturnsPooledArray(
        IMethodSymbol callee,
        int paramOrdinal,
        INamedTypeSymbol arrayPoolType,
        Compilation compilation,
        CancellationToken ct)
    {
        IMethodSymbol orig = callee.OriginalDefinition;
        if (paramOrdinal < 0 || paramOrdinal >= orig.Parameters.Length)
        {
            return false;
        }

        IOperation? body = TryGetSameCompilationBody(orig, compilation, ct);
        if (body is null)
        {
            return false;
        }

        IParameterSymbol param = orig.Parameters[paramOrdinal];
        foreach (IOperation op in body.DescendantsAndSelf())
        {
            if (op is IInvocationOperation inv
                && inv.TargetMethod.Name == "Return"
                && inv.TargetMethod.ContainingType is { OriginalDefinition: { } containing }
                && SymbolEqualityComparer.Default.Equals(containing, arrayPoolType)
                && inv.Arguments.Length > 0
                && ReferencesParameter(inv.Arguments[0].Value, param))
            {
                return true;
            }
        }

        return false;
    }

    public static bool CalleeMutatesParameter(
        IMethodSymbol callee,
        int paramOrdinal,
        HashSet<string> mutatingMethods,
        Compilation compilation,
        CancellationToken ct)
    {
        IMethodSymbol orig = callee.OriginalDefinition;
        if (paramOrdinal < 0 || paramOrdinal >= orig.Parameters.Length)
        {
            return false;
        }

        IOperation? body = TryGetSameCompilationBody(orig, compilation, ct);
        if (body is null)
        {
            return false;
        }

        IParameterSymbol param = orig.Parameters[paramOrdinal];
        foreach (IOperation op in body.DescendantsAndSelf())
        {
            switch (op)
            {
                case IAssignmentOperation assign when ReferencesParameterMember(assign.Target, param):
                    return true;
                case IIncrementOrDecrementOperation incDec when ReferencesParameterMember(incDec.Target, param):
                    return true;
                case IInvocationOperation inv
                    when inv.Instance is not null
                        && mutatingMethods.Contains(inv.TargetMethod.Name)
                        && (ReferencesParameter(inv.Instance, param) || ReferencesParameterMember(inv.Instance, param)):
                    return true;
            }
        }

        return false;
    }

    private static bool ReferencesParameter(IOperation op, IParameterSymbol param)
    {
        IOperation current = Unwrap(op);
        return current is IParameterReferenceOperation pr
            && SymbolEqualityComparer.Default.Equals(pr.Parameter, param);
    }

    private static bool ReferencesParameterMember(IOperation op, IParameterSymbol param)
    {
        IOperation? current = Unwrap(op);
        bool sawMember = false;
        while (current is not null)
        {
            switch (current)
            {
                case IFieldReferenceOperation f:
                    sawMember = true;
                    current = f.Instance is not null ? Unwrap(f.Instance) : null;
                    break;
                case IPropertyReferenceOperation p:
                    sawMember = true;
                    current = p.Instance is not null ? Unwrap(p.Instance) : null;
                    break;
                case IArrayElementReferenceOperation a:
                    sawMember = true;
                    current = Unwrap(a.ArrayReference);
                    break;
                case IParameterReferenceOperation pr:
                    return sawMember && SymbolEqualityComparer.Default.Equals(pr.Parameter, param);
                default:
                    return false;
            }
        }

        return false;
    }

    private static IOperation Unwrap(IOperation op)
    {
        IOperation current = op;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current;
    }
}
