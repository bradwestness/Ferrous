using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

/// <summary>
/// Tracks compilation-wide writes to private integral backing fields so
/// <see cref="UncheckedEnumCastAnalyzer"/> can exempt fields that are only ever
/// written with values originating from the target enum type (e.g., atomic <c>int</c>
/// state fields manipulated via <c>Volatile</c> / <c>Interlocked</c>).
/// </summary>
internal sealed class EnumBackingFieldTracker
{
    private readonly ConcurrentDictionary<IFieldSymbol, FieldWriteSummary> _fieldWrites =
        new(SymbolEqualityComparer.Default);

    public void CollectPrivateFieldWrites(IOperation root)
    {
        foreach (IOperation op in root.DescendantsAndSelf())
        {
            switch (op)
            {
                case IFieldInitializerOperation fieldInit:
                    foreach (IFieldSymbol field in fieldInit.InitializedFields)
                    {
                        if (IsTrackablePrivateIntegralField(field))
                        {
                            FieldWriteSummary summary = _fieldWrites.GetOrAdd(field, static _ => new FieldWriteSummary());
                            summary.RecordInitializer(ExtractCastSourceEnum(fieldInit.Value));
                        }
                    }

                    break;

                case ISimpleAssignmentOperation assign when assign.Target is IFieldReferenceOperation fieldRef
                    && IsTrackablePrivateIntegralField(fieldRef.Field):
                    _fieldWrites.GetOrAdd(fieldRef.Field, static _ => new FieldWriteSummary())
                        .RecordWrite(ExtractCastSourceEnum(assign.Value));
                    break;

                case ICompoundAssignmentOperation compound when compound.Target is IFieldReferenceOperation fieldRef
                    && IsTrackablePrivateIntegralField(fieldRef.Field):
                    _fieldWrites.GetOrAdd(fieldRef.Field, static _ => new FieldWriteSummary()).MarkInvalid();
                    break;

                case IIncrementOrDecrementOperation incDec when incDec.Target is IFieldReferenceOperation fieldRef
                    && IsTrackablePrivateIntegralField(fieldRef.Field):
                    _fieldWrites.GetOrAdd(fieldRef.Field, static _ => new FieldWriteSummary()).MarkInvalid();
                    break;

                case IArgumentOperation arg when arg.Parameter is { RefKind: RefKind.Ref or RefKind.Out }
                    && arg.Value is IFieldReferenceOperation fieldRef
                    && IsTrackablePrivateIntegralField(fieldRef.Field):
                    RecordRefArgumentUsage(arg, fieldRef.Field);
                    break;
            }
        }
    }

    public bool IsBackingFieldSafe(IFieldSymbol field, INamedTypeSymbol enumType)
    {
        if (!_fieldWrites.TryGetValue(field, out FieldWriteSummary? summary))
        {
            return HasZeroEnumMember(enumType);
        }

        return summary.IsSafeFor(enumType);
    }

    public static IFieldSymbol? TryGetPrivateBackingField(IOperation operand)
    {
        IOperation current = operand;
        while (current is IConversionOperation c)
        {
            current = c.Operand;
        }

        if (current is IFieldReferenceOperation fieldRef)
        {
            return IsTrackablePrivateIntegralField(fieldRef.Field) ? fieldRef.Field : null;
        }

        if (current is IInvocationOperation inv && inv.Arguments.Length >= 1)
        {
            string? containing = inv.TargetMethod.ContainingType?.ToDisplayString();
            string name = inv.TargetMethod.Name;
            if (((containing == "System.Threading.Volatile" && name == "Read")
                    || (containing == "System.Threading.Interlocked" && name is "Exchange" or "CompareExchange"))
                && inv.Arguments[0].Value is IFieldReferenceOperation argField
                && IsTrackablePrivateIntegralField(argField.Field))
            {
                return argField.Field;
            }
        }

        return null;
    }

    public static bool IsIntegralType(ITypeSymbol type)
    {
        return type.SpecialType is
            SpecialType.System_SByte or
            SpecialType.System_Byte or
            SpecialType.System_Int16 or
            SpecialType.System_UInt16 or
            SpecialType.System_Int32 or
            SpecialType.System_UInt32 or
            SpecialType.System_Int64 or
            SpecialType.System_UInt64 or
            SpecialType.System_IntPtr or
            SpecialType.System_UIntPtr;
    }

    private void RecordRefArgumentUsage(IArgumentOperation arg, IFieldSymbol field)
    {
        if (arg.Parent is not IInvocationOperation inv)
        {
            _fieldWrites.GetOrAdd(field, static _ => new FieldWriteSummary()).MarkInvalid();
            return;
        }

        string? containing = inv.TargetMethod.ContainingType?.ToDisplayString();
        if (containing == "System.Threading.Volatile" && inv.TargetMethod.Name == "Read")
        {
            return;
        }

        if (((containing == "System.Threading.Volatile" && inv.TargetMethod.Name == "Write")
                || (containing == "System.Threading.Interlocked" && inv.TargetMethod.Name is "Exchange" or "CompareExchange"))
            && inv.Arguments.Length >= 2)
        {
            _fieldWrites.GetOrAdd(field, static _ => new FieldWriteSummary())
                .RecordWrite(ExtractCastSourceEnum(inv.Arguments[1].Value));
            return;
        }

        _fieldWrites.GetOrAdd(field, static _ => new FieldWriteSummary()).MarkInvalid();
    }

    private static bool IsTrackablePrivateIntegralField(IFieldSymbol field)
        => field is { DeclaredAccessibility: Accessibility.Private, IsConst: false }
            && IsIntegralType(field.Type);

    private static INamedTypeSymbol? ExtractCastSourceEnum(IOperation operation)
    {
        IOperation current = operation;
        while (current is IConversionOperation conv)
        {
            if (conv.Operand.Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
            {
                return enumType;
            }

            current = conv.Operand;
        }

        return null;
    }

    private static bool HasZeroEnumMember(INamedTypeSymbol enumType)
    {
        foreach (ISymbol member in enumType.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: true, HasConstantValue: true, ConstantValue: { } val })
            {
                try
                {
                    if (Convert.ToInt64(val, CultureInfo.InvariantCulture) == 0)
                    {
                        return true;
                    }
                }
                catch (OverflowException)
                {
                    // Ignore ulong values exceeding Int64.MaxValue.
                }
            }
        }

        return false;
    }

    private sealed class FieldWriteSummary
    {
        private readonly object _gate = new();
        private bool _hasInvalidWrite;
        private bool _hasInitializer;
        private INamedTypeSymbol? _writtenEnum;

        public void RecordInitializer(INamedTypeSymbol? sourceEnum)
        {
            lock (_gate)
            {
                _hasInitializer = true;
                RecordEnumLocked(sourceEnum);
            }
        }

        public void RecordWrite(INamedTypeSymbol? sourceEnum)
        {
            lock (_gate)
            {
                RecordEnumLocked(sourceEnum);
            }
        }

        public void MarkInvalid()
        {
            lock (_gate)
            {
                _hasInvalidWrite = true;
            }
        }

        public bool IsSafeFor(INamedTypeSymbol targetEnum)
        {
            lock (_gate)
            {
                if (_hasInvalidWrite)
                {
                    return false;
                }

                if (!_hasInitializer && !HasZeroEnumMember(targetEnum))
                {
                    return false;
                }

                return _writtenEnum is null || SymbolEqualityComparer.Default.Equals(_writtenEnum, targetEnum);
            }
        }

        private void RecordEnumLocked(INamedTypeSymbol? sourceEnum)
        {
            if (sourceEnum is null)
            {
                _hasInvalidWrite = true;
                return;
            }

            if (_writtenEnum is null)
            {
                _writtenEnum = sourceEnum;
            }
            else if (!SymbolEqualityComparer.Default.Equals(_writtenEnum, sourceEnum))
            {
                _hasInvalidWrite = true;
            }
        }
    }
}
