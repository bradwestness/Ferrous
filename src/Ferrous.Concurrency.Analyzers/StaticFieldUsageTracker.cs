using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// Tracks compilation-wide references to non-public static fields (for <c>FE0501</c>) and
/// inspects collection mutation/escape inside lambdas (for <c>FE0500</c>).
/// </summary>
internal sealed class StaticFieldUsageTracker
{
    private static readonly ImmutableHashSet<string> MutatingCollectionMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Add",
        "AddRange",
        "AddFirst",
        "AddLast",
        "AddAfter",
        "AddBefore",
        "Remove",
        "RemoveAt",
        "RemoveAll",
        "RemoveRange",
        "RemoveFirst",
        "RemoveLast",
        "Clear",
        "Insert",
        "InsertRange",
        "Sort",
        "Reverse",
        "Enqueue",
        "Dequeue",
        "Push",
        "Pop",
        "TryAdd",
        "TryPop",
        "TryDequeue",
        "UnionWith",
        "IntersectWith",
        "ExceptWith",
        "SymmetricExceptWith",
        "TrimExcess",
        "EnsureCapacity",
        "SetValue");

    private static readonly ImmutableHashSet<string> ReadOnlyCollectionInterfaceNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "System.Collections.Generic.IEnumerable`1",
        "System.Collections.Generic.IReadOnlyCollection`1",
        "System.Collections.Generic.IReadOnlyList`1",
        "System.Collections.Generic.IReadOnlySet`1",
        "System.Collections.Generic.IReadOnlyDictionary`2",
        "System.ReadOnlySpan`1",
        "System.ReadOnlyMemory`1",
        "System.Collections.IEnumerable");

    private static readonly ImmutableHashSet<string> ReadOnlyMemoryExtensionMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "SequenceEqual",
        "SequenceCompareTo",
        "IndexOf",
        "LastIndexOf",
        "IndexOfAny",
        "LastIndexOfAny",
        "IndexOfAnyExcept",
        "LastIndexOfAnyExcept",
        "Contains",
        "ContainsAny",
        "StartsWith",
        "EndsWith",
        "BinarySearch",
        "Count",
        "Overlaps",
        "CommonPrefixLength");

    private readonly ConcurrentDictionary<IFieldSymbol, FieldState> _fields = new(SymbolEqualityComparer.Default);

    public static bool IsNonPublicField(IFieldSymbol field)
    {
        if (field.DeclaredAccessibility is Accessibility.Private or Accessibility.Internal)
        {
            return true;
        }

        for (INamedTypeSymbol? cur = field.ContainingType; cur is not null; cur = cur.ContainingType)
        {
            if (cur.IsFileLocal || cur.DeclaredAccessibility is Accessibility.Private or Accessibility.Internal)
            {
                return true;
            }
        }

        return false;
    }

    public void RegisterCandidate(IFieldSymbol field)
    {
        IFieldSymbol key = field.OriginalDefinition;
        _fields.GetOrAdd(key, static f => new FieldState(f));
    }

    public void RecordReference(IFieldReferenceOperation fieldRef)
    {
        IFieldSymbol field = fieldRef.Field.OriginalDefinition;
        if (!field.IsStatic || field.IsConst || field.IsImplicitlyDeclared)
        {
            return;
        }

        if (!IsNonPublicField(field))
        {
            return;
        }

        if (ConcurrencyTypeInspector.HasAttribute(field, "System.ThreadStaticAttribute"))
        {
            return;
        }

        bool isUnsafeCandidate = !field.IsReadOnly || ConcurrencyTypeInspector.IsMutableCollectionOrArray(field.Type);
        if (!isUnsafeCandidate)
        {
            return;
        }

        FieldState state = _fields.GetOrAdd(field, static f => new FieldState(f));
        state.MarkReferenced();

        if (!field.IsReadOnly)
        {
            if (!IsInterlockedOrVolatileAccess(fieldRef))
            {
                state.MarkNonInterlockedAccess();
            }
        }
        else if (ConcurrencyTypeInspector.IsMutableCollectionOrArray(field.Type))
        {
            if (IsMutatedOrEscapedUsage(fieldRef))
            {
                state.MarkMutatedOrEscaped();
            }
        }
    }

    public void ReportDiagnostics(Action<IFieldSymbol> reportField)
    {
        foreach (FieldState state in _fields.Values)
        {
            IFieldSymbol field = state.Field;
            if (!field.IsReadOnly)
            {
                if (!ConcurrencyTypeInspector.IsMutableCollectionOrArray(field.Type)
                    && IsInterlockedCapableType(field.Type)
                    && state.HasReference
                    && !state.HasNonInterlockedAccess)
                {
                    continue;
                }

                reportField(field);
            }
            else if (ConcurrencyTypeInspector.IsMutableCollectionOrArray(field.Type))
            {
                if (!state.IsMutatedOrEscaped)
                {
                    continue;
                }

                reportField(field);
            }
        }
    }

    public static bool IsCollectionMutatedOrEscapedInLambda(IOperation lambdaBody, ISymbol targetSymbol)
    {
        foreach (IOperation op in lambdaBody.DescendantsAndSelf())
        {
            bool matches = op switch
            {
                ILocalReferenceOperation local => SymbolEqualityComparer.Default.Equals(local.Local, targetSymbol),
                IParameterReferenceOperation param => SymbolEqualityComparer.Default.Equals(param.Parameter, targetSymbol),
                IFieldReferenceOperation field => SymbolEqualityComparer.Default.Equals(field.Field.OriginalDefinition, targetSymbol.OriginalDefinition),
                _ => false,
            };

            if (matches && IsMutatedOrEscapedUsage(op))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsCollectionMutatedAfterBoundary(IOperation boundaryInvocation, ISymbol targetSymbol)
    {
        IOperation current = boundaryInvocation;
        while (current.Parent is not null)
        {
            IOperation parent = current.Parent;
            if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation or IMethodBodyOperation or IConstructorBodyOperation)
            {
                break;
            }

            if (parent is ILoopOperation loop)
            {
                if (IsCollectionMutatedOrEscapedInLambda(loop.Body, targetSymbol))
                {
                    return true;
                }
            }
            else if (parent is IBlockOperation block)
            {
                bool seenCurrent = false;
                foreach (IOperation sibling in block.Operations)
                {
                    if (sibling == current)
                    {
                        seenCurrent = true;
                        continue;
                    }

                    if (seenCurrent && IsCollectionMutatedOrEscapedInLambda(sibling, targetSymbol))
                    {
                        return true;
                    }
                }
            }

            current = parent;
        }

        return false;
    }

    private static bool IsInterlockedCapableType(ITypeSymbol type)
    {
        if (type.IsReferenceType)
        {
            return true;
        }

        return type.SpecialType is SpecialType.System_Int32
            or SpecialType.System_Int64
            or SpecialType.System_UInt32
            or SpecialType.System_UInt64
            or SpecialType.System_IntPtr
            or SpecialType.System_UIntPtr
            or SpecialType.System_Single
            or SpecialType.System_Double
            or SpecialType.System_Boolean
            or SpecialType.System_Byte
            or SpecialType.System_SByte
            or SpecialType.System_Int16
            or SpecialType.System_UInt16;
    }

    private static bool IsInterlockedOrVolatileAccess(IFieldReferenceOperation fieldRef)
    {
        IOperation? parent = fieldRef.Parent;
        while (parent is IConversionOperation { IsImplicit: true } or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        if (parent is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.In or RefKind.RefReadOnlyParameter } arg
            && arg.Parent is IInvocationOperation inv)
        {
            string? containingType = inv.TargetMethod.ContainingType?.ToDisplayString();
            return containingType is "System.Threading.Interlocked" or "System.Threading.Volatile";
        }

        return false;
    }

    private static bool IsMutatedOrEscapedUsage(IOperation reference)
    {
        IOperation current = reference;
        while (current.Parent is IConversionOperation { IsImplicit: true } or IParenthesizedOperation)
        {
            if (current.Parent is IConversionOperation conv && IsReadOnlyTargetType(conv.Type))
            {
                return false;
            }

            current = current.Parent;
        }

        IOperation? parent = current.Parent;
        switch (parent)
        {
            case IArrayElementReferenceOperation elemRef:
                return IsAssignmentTarget(elemRef);

            case IPropertyReferenceOperation propRef when propRef.Instance == current:
                return propRef.Property.IsIndexer && IsAssignmentTarget(propRef);

            case IInvocationOperation inv when inv.Instance == current:
                return MutatingCollectionMethods.Contains(inv.TargetMethod.Name);

            case IForEachLoopOperation loop when loop.Collection == current:
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals }:
            case IIsPatternOperation:
            case IIsTypeOperation:
            case IExpressionStatementOperation:
                return false;

            case IConditionalAccessOperation cond when cond.Operation == current:
                return IsConditionalAccessMutatingOrEscaping(cond);

            case IArgumentOperation arg:
                return IsMutatingOrEscapingArgument(arg);

            default:
                // Fail closed for returns, assignments, captures, tuples, explicit casts, etc.
                return true;
        }
    }

    private static bool IsConditionalAccessMutatingOrEscaping(IConditionalAccessOperation cond)
    {
        foreach (IOperation op in cond.WhenNotNull.DescendantsAndSelf())
        {
            if (op is IConditionalAccessInstanceOperation && IsMutatedOrEscapedUsage(op))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMutatingOrEscapingArgument(IArgumentOperation arg)
    {
        if (arg.Parameter is not null)
        {
            if (arg.Parameter.RefKind is RefKind.Ref or RefKind.Out)
            {
                return true;
            }

            if (IsReadOnlyTargetType(arg.Parameter.Type))
            {
                return false;
            }
        }

        if (arg.Parent is IInvocationOperation argInv
            && IsKnownReadOnlyMethod(argInv.TargetMethod))
        {
            return false;
        }

        return true;
    }

    private static bool IsAssignmentTarget(IOperation op)
    {
        return op.Parent switch
        {
            IAssignmentOperation assign => assign.Target == op,
            IIncrementOrDecrementOperation inc => inc.Target == op,
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation { Symbol.IsRef: true } } => true,
            IReturnOperation ret => ret.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax
            {
                Expression: Microsoft.CodeAnalysis.CSharp.Syntax.RefExpressionSyntax,
            }
                or Microsoft.CodeAnalysis.CSharp.Syntax.ArrowExpressionClauseSyntax
            {
                Expression: Microsoft.CodeAnalysis.CSharp.Syntax.RefExpressionSyntax,
            },
            _ => false,
        };
    }

    private static bool IsReadOnlyTargetType(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        string metadataName = ConcurrencyTypeInspector.GetFullMetadataName(named.OriginalDefinition);
        return ReadOnlyCollectionInterfaceNames.Contains(metadataName);
    }

    private static bool IsKnownReadOnlyMethod(IMethodSymbol method)
    {
        string? containingType = method.ContainingType?.ToDisplayString();
        if (containingType == "System.Linq.Enumerable")
        {
            return true;
        }

        if (containingType == "System.MemoryExtensions")
        {
            if (ReadOnlyMemoryExtensionMethods.Contains(method.Name))
            {
                return true;
            }

            return method.Name is "AsSpan" or "AsMemory" && IsReadOnlyTargetType(method.ReturnType);
        }

        if (method.ContainingType?.SpecialType == SpecialType.System_String
            && method.Name is "Join" or "Concat")
        {
            return true;
        }

        if (containingType == "System.Array"
            && method.Name is "IndexOf" or "LastIndexOf" or "BinarySearch" or "Exists" or "Find" or "FindIndex" or "TrueForAll")
        {
            return true;
        }

        return false;
    }

    private sealed class FieldState(IFieldSymbol field)
    {
        private volatile bool _hasReference;
        private volatile bool _hasNonInterlockedAccess;
        private volatile bool _isMutatedOrEscaped;

        public IFieldSymbol Field { get; } = field;

        public bool HasReference => _hasReference;

        public bool HasNonInterlockedAccess => _hasNonInterlockedAccess;

        public bool IsMutatedOrEscaped => _isMutatedOrEscaped;

        public void MarkReferenced() => _hasReference = true;

        public void MarkNonInterlockedAccess() => _hasNonInterlockedAccess = true;

        public void MarkMutatedOrEscaped() => _isMutatedOrEscaped = true;
    }
}
