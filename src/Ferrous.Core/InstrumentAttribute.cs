namespace Ferrous;

/// <summary>
/// Marks a <c>partial</c> method for compile-time <c>System.Diagnostics.Activity</c> span
/// instrumentation inspired by Rust's <c>#[tracing::instrument]</c>.
/// The <c>Ferrous.Unions</c> source generator emits a <c>System.Diagnostics.ActivitySource</c> span
/// wrapping a companion <c>{MethodName}Core(...)</c> implementation and automatically records
/// non-skipped parameter values as activity tags.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class InstrumentAttribute : Attribute
{
    /// <summary>
    /// Initializes a new <see cref="InstrumentAttribute"/> with an optional span name.
    /// </summary>
    /// <param name="name">Optional custom span name. Defaults to <c>TypeName.MethodName</c>.</param>
    public InstrumentAttribute(string? name = null)
    {
        Name = name;
    }

    /// <summary>Gets the optional custom span name.</summary>
    public string? Name { get; }

    /// <summary>
    /// Gets or sets the optional <c>ActivitySource</c> name. Defaults to the containing type's full name.
    /// </summary>
    public string? SourceName { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether method parameters should be omitted from activity tags.
    /// </summary>
    public bool SkipParameters { get; set; }
}
