namespace Ferrous;

/// <summary>
/// Marks an <c>enum</c> type as requiring exhaustive handling in <c>switch</c> expressions
/// and statements even when a discard/default arm is present (enforced by <c>Ferrous.Pedantic</c> <c>FE0400</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Enum, Inherited = false)]
public sealed class ExhaustiveAttribute : Attribute
{
}

/// <summary>
/// Marks a method, constructor, or property as non-throwing (enforced by <c>Ferrous.Pedantic</c> <c>FE0402</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property, Inherited = false)]
public sealed class NoThrowAttribute : Attribute
{
}

/// <summary>
/// Marks a <c>struct</c> as forbidding default/uninitialized construction via <c>default</c>,
/// parameterless <c>new()</c>, or uninitialized fields/arrays (enforced by <c>Ferrous.Pedantic</c> <c>FE0404</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class NoDefaultAttribute : Attribute
{
}
