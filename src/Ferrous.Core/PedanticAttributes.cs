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

/// <summary>
/// Marks a method, constructor, or property as zero-allocation (enforced by <c>Ferrous.Pedantic</c> <c>FE0413</c>).
/// Implicit struct boxing, reference-type allocations, closure captures, and implicit <c>params</c> arrays are flagged.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property, Inherited = false)]
public sealed class NoAllocAttribute : Attribute
{
}

/// <summary>
/// Marks a method, constructor, property, or type as requiring explicit checked or saturating
/// integer arithmetic (enforced by <c>Ferrous.Pedantic</c> <c>FE0414</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class CheckedAttribute : Attribute
{
}

/// <summary>
/// Marks an <c>abstract</c> class or record hierarchy as closed so <c>switch</c> expressions and statements
/// must exhaustively handle all derived types in the compilation (enforced by <c>Ferrous.Pedantic</c> <c>FE0400</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ClosedAttribute : Attribute
{
}

/// <summary>
/// Marks a parameter, field, or property as deeply immutable (approximating Rust's <c>&amp;T</c>).
/// Property/field setters and mutating collection calls on the annotated symbol or its nested members
/// are flagged by <c>Ferrous.Pedantic</c> (<c>FE0418</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class ImmutableAttribute : Attribute
{
}
