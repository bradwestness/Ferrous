using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Classifies collection mutations, <c>CollectionsMarshal</c> borrows, and receiver identity
/// for <see cref="CollectionMutationAnalyzer"/> and <see cref="CollectionsMarshalBorrowAnalyzer"/>.
/// </summary>
internal static class CollectionMutationHelpers
{
    private static readonly HashSet<string> MutatingMethods =
    [
        "Add", "AddRange", "Remove", "RemoveAt", "RemoveAll", "Clear", "Insert", "InsertRange",
        "EnsureCapacity", "TrimExcess", "TryAdd", "SetCount", "Push", "Pop", "Enqueue", "Dequeue",
        "AddFirst", "AddLast", "RemoveFirst", "RemoveLast",
    ];

    public static bool TryGetMarshalBorrowKind(IMethodSymbol method, out string? kind)
    {
        if (method.ContainingType?.ToDisplayString() == "System.Runtime.InteropServices.CollectionsMarshal")
        {
            if (method.Name == "AsSpan")
            {
                kind = "span";
                return true;
            }

            if (method.Name is "GetValueRefOrNullRef" or "GetValueRefOrAddDefault")
            {
                kind = "ref";
                return true;
            }
        }

        kind = null;
        return false;
    }

    public static bool TryGetCollectionMutation(
        IOperation operation,
        out ISymbol? collection,
        out string? mutationName)
        => TryGetCollectionMutation(operation, out collection, out _, out mutationName);

    public static bool TryGetCollectionMutation(
        IOperation operation,
        out ISymbol? collection,
        out IOperation? targetOperation,
        out string? mutationName)
    {
        if (operation is IInvocationOperation inv
            && inv.Instance is not null
            && MutatingMethods.Contains(inv.TargetMethod.Name)
            && ExtractCollectionSymbol(inv.Instance) is { } target)
        {
            collection = target;
            targetOperation = inv.Instance;
            mutationName = $"{inv.TargetMethod.Name}()";
            return true;
        }

        if (operation is IInvocationOperation staticInv
            && staticInv.TargetMethod.Name == "SetCount"
            && staticInv.TargetMethod.ContainingType?.ToDisplayString() == "System.Runtime.InteropServices.CollectionsMarshal"
            && staticInv.Arguments.Length > 0
            && ExtractCollectionSymbol(staticInv.Arguments[0].Value) is { } listTarget)
        {
            collection = listTarget;
            targetOperation = staticInv.Arguments[0].Value;
            mutationName = "CollectionsMarshal.SetCount()";
            return true;
        }

        if (operation is ISimpleAssignmentOperation { Target: IPropertyReferenceOperation { Property.IsIndexer: true, Instance: not null } propRef }
            && ExtractCollectionSymbol(propRef.Instance) is { } dictTarget
            && IsDictionaryType(propRef.Instance.Type))
        {
            collection = dictTarget;
            targetOperation = propRef.Instance;
            mutationName = "indexer assignment";
            return true;
        }

        collection = null;
        targetOperation = null;
        mutationName = null;
        return false;
    }

    public static bool HaveMatchingReceiver(IOperation collectionOp, IOperation? targetOp)
    {
        if (targetOp is null)
        {
            return true;
        }

        if (Unwrap(collectionOp) is not IFieldReferenceOperation colField
            || Unwrap(targetOp) is not IFieldReferenceOperation targetField)
        {
            return true;
        }

        if (colField.Instance is null || targetField.Instance is null)
        {
            return colField.Instance is null && targetField.Instance is null;
        }

        IOperation colInst = Unwrap(colField.Instance);
        IOperation targetInst = Unwrap(targetField.Instance);
        if (colInst is IInstanceReferenceOperation && targetInst is IInstanceReferenceOperation)
        {
            return true;
        }

        ISymbol? colRecv = ExtractCollectionSymbol(colInst);
        ISymbol? targetRecv = ExtractCollectionSymbol(targetInst);
        return colRecv is not null && SymbolEqualityComparer.Default.Equals(colRecv, targetRecv);
    }

    public static ISymbol? ExtractCollectionSymbol(IOperation operation)
    {
        return Unwrap(operation) switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation param => param.Parameter,
            IFieldReferenceOperation field => field.Field,
            _ => null,
        };
    }

    public static IOperation Unwrap(IOperation operation)
    {
        IOperation current = operation;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current;
    }

    private static bool IsDictionaryType(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        string name = named.OriginalDefinition.ToDisplayString();
        return name is "System.Collections.Generic.Dictionary<TKey, TValue>"
            or "System.Collections.Generic.IDictionary<TKey, TValue>";
    }
}
