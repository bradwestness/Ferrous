namespace Ferrous;

/// <summary>
/// Indicates that a return value or an instance of the annotated type should not be silently ignored.
/// Equivalent to Rust's <c>#[must_use]</c> attribute.
/// </summary>
[AttributeUsage(
    AttributeTargets.Method |
    AttributeTargets.Constructor |
    AttributeTargets.Class |
    AttributeTargets.Struct |
    AttributeTargets.Interface |
    AttributeTargets.Delegate,
    Inherited = false)]
public sealed class MustUseAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MustUseAttribute"/> class.
    /// </summary>
    public MustUseAttribute()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MustUseAttribute"/> class with an explanatory reason.
    /// </summary>
    /// <param name="reason">A message explaining why the value must be used.</param>
    public MustUseAttribute(string reason)
    {
        Reason = reason;
    }

    /// <summary>
    /// Gets the optional reason explaining why the value must be used.
    /// </summary>
    public string? Reason { get; }
}
