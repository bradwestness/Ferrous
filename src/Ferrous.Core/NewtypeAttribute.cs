namespace Ferrous;

/// <summary>
/// Marks a <c>readonly partial struct</c> as a zero-overhead Rust-style newtype wrapper
/// around <see cref="UnderlyingType"/>. <c>Ferrous.Unions</c> generates <c>Value</c>,
/// equality, comparison, parsing, span formatting, <c>[NoDefault]</c>, and a NativeAOT-safe
/// <c>System.Text.Json</c> converter.
/// </summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class NewtypeAttribute : Attribute
{
    /// <summary>
    /// Initializes a new <see cref="NewtypeAttribute"/> wrapping <paramref name="underlyingType"/>.
    /// </summary>
    /// <param name="underlyingType">The wrapped underlying type (e.g., <c>typeof(Guid)</c> or <c>typeof(int)</c>).</param>
    public NewtypeAttribute(Type underlyingType)
    {
        UnderlyingType = underlyingType ?? throw new ArgumentNullException(nameof(underlyingType));
    }

    /// <summary>
    /// Gets the wrapped underlying type.
    /// </summary>
    public Type UnderlyingType { get; }

    /// <summary>
    /// Gets or sets whether to emit a NativeAOT-safe <c>System.Text.Json</c> converter when
    /// <c>System.Text.Json</c> is referenced. Defaults to <see langword="true"/>.
    /// </summary>
    public bool GenerateJsonConverter { get; set; } = true;

    /// <summary>
    /// Gets or sets whether to allow default initialization without <c>[NoDefault]</c> enforcement.
    /// Defaults to <see langword="false"/> (emits <c>[NoDefault]</c>).
    /// </summary>
    public bool AllowDefault { get; set; }
}
