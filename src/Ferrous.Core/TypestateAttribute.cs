namespace Ferrous;

/// <summary>
/// Marks a type as a state in a linear typestate protocol enforced by <c>Ferrous.States</c>
/// and <c>Ferrous.Ownership</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class TypestateAttribute : Attribute
{
    /// <summary>
    /// Gets or sets a value indicating whether this state is an entry (initial) state
    /// that may be constructed directly by callers. Non-initial states (<see langword="false"/>)
    /// may only be produced by <see cref="ConsumesSelfAttribute"/> transition methods.
    /// </summary>
    public bool IsInitial { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this state is a terminal (end-of-lifecycle) state
    /// that is allowed to fall out of scope without transitioning or being consumed
    /// (enforced by <c>Ferrous.States</c> <c>FE0303</c>).
    /// </summary>
    public bool IsTerminal { get; set; }
}

/// <summary>
/// Marks a <see cref="TypestateAttribute"/> type as a terminal (end-of-lifecycle) state
/// that is allowed to fall out of scope without transitioning or being consumed
/// (enforced by <c>Ferrous.States</c> <c>FE0303</c>). Prefer <c>[Typestate(IsTerminal = true)]</c>
/// for new code.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class TerminalStateAttribute : Attribute
{
}
