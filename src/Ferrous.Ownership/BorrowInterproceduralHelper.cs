using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Same-compilation interprocedural escape checker for <c>[Borrow]</c> / <c>[BorrowMut]</c>
/// arguments passed into unannotated helper methods (<c>FE0203</c>).
/// </summary>
internal static class BorrowInterproceduralHelper
{
    public static bool CalleeEscapesParameter(
        IMethodSymbol callee,
        int paramOrdinal,
        HashSet<string> collectionStoreMethods,
        Compilation compilation,
        CancellationToken ct)
    {
        IMethodSymbol orig = callee.OriginalDefinition;
        if (paramOrdinal < 0
            || paramOrdinal >= orig.Parameters.Length
            || !SymbolEqualityComparer.Default.Equals(orig.ContainingAssembly, compilation.Assembly)
            || orig.DeclaringSyntaxReferences.Length == 0)
        {
            return false;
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
            return false;
        }

        SemanticModel model = compilation.GetSemanticModel(syntax.SyntaxTree);
        IOperation? body = model.GetOperation(bodySyntax, ct);
        if (body is null)
        {
            return false;
        }

        IParameterSymbol param = orig.Parameters[paramOrdinal];
        foreach (IOperation op in body.DescendantsAndSelf())
        {
            switch (op)
            {
                case ISimpleAssignmentOperation assign
                    when assign.Target is IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation
                        && ReferencesParameter(assign.Value, param):
                    return true;

                case IInvocationOperation inv
                    when inv.Instance is IFieldReferenceOperation or IPropertyReferenceOperation
                        && collectionStoreMethods.Contains(inv.TargetMethod.Name):
                    foreach (IArgumentOperation arg in inv.Arguments)
                    {
                        if (ReferencesParameter(arg.Value, param))
                        {
                            return true;
                        }
                    }

                    break;

                case IAnonymousFunctionOperation lambda when lambda.SemanticModel is not null:
                    DataFlowAnalysis? flow = lambda.SemanticModel.AnalyzeDataFlow(lambda.Syntax);
                    if (flow is not null && flow.Succeeded && flow.CapturedInside.Contains(param, SymbolEqualityComparer.Default))
                    {
                        return true;
                    }

                    break;
            }
        }

        return false;
    }

    private static bool ReferencesParameter(IOperation op, IParameterSymbol param)
    {
        IOperation current = op;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current is IParameterReferenceOperation pr
            && SymbolEqualityComparer.Default.Equals(pr.Parameter, param);
    }
}
