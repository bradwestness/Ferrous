namespace Ferrous;

/// <summary>
/// Marks a parameter as consuming ownership of the passed argument.
/// Once a local variable is passed to a <see cref="ConsumingAttribute"/> parameter,
/// subsequent reads or mutations of that variable are flagged by <c>Ferrous.Ownership</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
public sealed class ConsumingAttribute : Attribute
{
}

/// <summary>
/// Marks an instance method as consuming <c>this</c> (the receiver) during a state transition.
/// Used by <c>Ferrous.Ownership</c> and <c>Ferrous.States</c> to enforce linear typestate protocols.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class ConsumesSelfAttribute : Attribute
{
}
