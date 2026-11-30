namespace Ferrous;

/// <summary>
/// Marks an <c>enum</c> for zero-allocation <c>TryFrom</c> / <c>IsDefined</c> source generation
/// in <c>Ferrous.Unions</c> as an idiomatic companion to <c>FE0429</c> (unchecked enum casts).
/// Emits a <c>&lt;EnumName&gt;TryFrom</c> static helper returning
/// <c>Result&lt;TEnum, TUnderlying&gt;</c> (when <c>Ferrous.Results</c> is referenced) and
/// <c>bool TryFrom(TUnderlying, out TEnum)</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Enum, Inherited = false)]
public sealed class TryFromEnumAttribute : Attribute
{
}
