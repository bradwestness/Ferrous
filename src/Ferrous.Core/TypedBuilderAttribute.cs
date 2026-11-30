namespace Ferrous;

/// <summary>
/// Marks a <c>partial</c> class, struct, or record for compile-time typestate builder generation
/// (inspired by Rust's <c>bon</c> / <c>typed-builder</c>). <c>Ferrous.Unions</c> generates a
/// zero-allocation <c>readonly struct</c> stage chain where every required parameter or
/// <c>required</c> property must be supplied before <c>Build()</c> becomes callable.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class TypedBuilderAttribute : Attribute
{
}
