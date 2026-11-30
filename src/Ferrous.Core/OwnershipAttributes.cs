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

/// <summary>
/// Marks a parameter as taking a shared (read-only) borrow of the passed argument.
/// Enforced by <c>Ferrous.Ownership</c> (<c>FE0202</c> exclusivity and <c>FE0203</c> escape checks).
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
public sealed class BorrowAttribute : Attribute
{
}

/// <summary>
/// Marks a parameter as taking an exclusive mutable borrow of the passed argument.
/// Enforced by <c>Ferrous.Ownership</c> (<c>FE0202</c> aliasing-XOR-mutability and <c>FE0203</c> escape checks).
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
public sealed class BorrowMutAttribute : Attribute
{
}
