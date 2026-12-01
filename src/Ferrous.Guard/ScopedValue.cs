namespace Ferrous.Guard;

/// <summary>
/// Factory helpers for creating delegate-free RAII <see cref="ScopedValue{T}"/> guards.
/// </summary>
public static class ScopedValue
{
    /// <summary>
    /// Temporarily assigns <paramref name="temporaryValue"/> to <paramref name="target"/> and returns a
    /// stack-allocated <see cref="ScopedValue{T}"/> guard that restores the previous value on disposal.
    /// </summary>
    /// <typeparam name="T">The target value type.</typeparam>
    /// <param name="target">A reference to the field or local variable to temporarily mutate.</param>
    /// <param name="temporaryValue">The temporary value to assign for the duration of the scope.</param>
    /// <returns>A stack-allocated <see cref="ScopedValue{T}"/> that must be bound to a <c>using var</c>.</returns>
    [MustUse("A ScopedValue must be bound to a `using var` declaration so the previous value is restored on scope exit.")]
    public static ScopedValue<T> Set<T>(ref T target, T temporaryValue) => new(ref target, temporaryValue);
}

/// <summary>
/// A zero-allocation, delegate-free RAII guard using C# <c>ref</c> fields that temporarily replaces
/// a target variable or field and restores its previous value when disposed (exiting a <c>using</c> scope),
/// unless dismissed beforehand.
/// </summary>
/// <typeparam name="T">The target value type.</typeparam>
[MustUse("A ScopedValue must be bound to a `using var` declaration so the previous value is restored on scope exit.")]
public ref struct ScopedValue<T> : IDisposable
{
    private ref T _target;
    private readonly T _previous;
    private bool _active;

    /// <summary>
    /// Temporarily assigns <paramref name="temporaryValue"/> to <paramref name="target"/> and captures
    /// the previous value for restoration on <see cref="Dispose"/>.
    /// </summary>
    /// <param name="target">A reference to the variable or field to temporarily overwrite.</param>
    /// <param name="temporaryValue">The temporary value to store while this guard is active.</param>
    public ScopedValue(ref T target, T temporaryValue)
    {
        _target = ref target;
        _previous = target;
        target = temporaryValue;
        _active = true;
    }

    /// <summary>Gets a value indicating whether this guard will still restore the previous value on disposal.</summary>
    public readonly bool IsActive => _active;

    /// <summary>Gets the original value captured before the temporary assignment.</summary>
    public readonly T PreviousValue => _previous;

    /// <summary>Disarms the guard so the temporary value remains in place when leaving scope.</summary>
    public void Dismiss() => _active = false;

    /// <summary>
    /// Restores the original value to the target reference if the guard is still active.
    /// Subsequent calls are safe no-ops.
    /// </summary>
    public void Dispose()
    {
        if (_active)
        {
            _active = false;
            _target = _previous;
        }
    }
}
