namespace Ferrous;

/// <summary>
/// Marks a <c>partial struct</c> for zero-allocation fixed-capacity <c>[InlineArray]</c>-backed
/// vector source generation in <c>Ferrous.Unions</c> (Rust's <c>arrayvec::ArrayVec</c> / <c>heapless::Vec</c>).
/// For generic <c>partial struct Vec&lt;T&gt;</c>, omit <c>elementType</c>; for non-generic
/// <c>partial struct IntVec</c>, pass <c>typeof(int)</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class InlineVecAttribute : Attribute
{
    /// <summary>Initializes a new <see cref="InlineVecAttribute"/> for a single-type-parameter generic <c>partial struct</c>.</summary>
    /// <param name="capacity">The positive fixed inline capacity.</param>
    public InlineVecAttribute(int capacity)
    {
        Capacity = capacity;
    }

    /// <summary>Initializes a new <see cref="InlineVecAttribute"/> for a non-generic <c>partial struct</c> with an explicit element type.</summary>
    /// <param name="capacity">The positive fixed inline capacity.</param>
    /// <param name="elementType">The element type stored inline.</param>
    public InlineVecAttribute(int capacity, Type elementType)
    {
        Capacity = capacity;
        ElementType = elementType;
    }

    /// <summary>Gets the fixed inline capacity.</summary>
    public int Capacity { get; }

    /// <summary>Gets the optional explicit element type for non-generic <c>partial struct</c> declarations.</summary>
    public Type? ElementType { get; }
}
