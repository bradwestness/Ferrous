#pragma warning disable FE0406 // Clearing generic TState field on dispose uses default!
namespace Ferrous.Guard;

/// <summary>
/// A stack-allocated scope guard that executes a callback when disposed (exiting a <c>using</c> scope),
/// unless dismissed beforehand. Equivalent to Rust's <c>Drop</c> / <c>defer</c> pattern.
/// </summary>
[MustUse("A ScopeGuard must be bound to a `using var` declaration so it runs on scope exit.")]
public ref struct ScopeGuard : IDisposable
{
    private Action? _onDispose;

    private ScopeGuard(Action onDispose)
    {
        _onDispose = onDispose;
    }

    /// <summary>
    /// Gets a value indicating whether this guard is still active and will run on disposal.
    /// </summary>
    public readonly bool IsActive => _onDispose is not null;

    /// <summary>
    /// Creates a new scope guard that executes <paramref name="onDispose"/> when leaving scope.
    /// </summary>
    /// <param name="onDispose">The cleanup action to execute.</param>
    /// <returns>A stack-allocated <see cref="ScopeGuard"/>.</returns>
    public static ScopeGuard Defer(Action onDispose)
    {
        ArgumentNullException.ThrowIfNull(onDispose);
        return new ScopeGuard(onDispose);
    }

    /// <summary>
    /// Creates a zero-allocation scope guard passing explicit <paramref name="state"/> to a static callback,
    /// avoiding closure heap allocations.
    /// </summary>
    /// <typeparam name="TState">The type of state forwarded to the cleanup callback.</typeparam>
    /// <param name="state">The state value passed to <paramref name="onDispose"/>.</param>
    /// <param name="onDispose">The cleanup callback to execute (prefer a <c>static</c> lambda).</param>
    /// <returns>A stack-allocated <see cref="ScopeGuard{TState}"/>.</returns>
    public static ScopeGuard<TState> Defer<TState>(TState state, Action<TState> onDispose)
    {
        ArgumentNullException.ThrowIfNull(onDispose);
        return new ScopeGuard<TState>(state, onDispose);
    }

    /// <summary>
    /// Disarms the guard so that disposing it becomes a no-op (useful for commit/rollback flows).
    /// </summary>
    public void Dismiss() => _onDispose = null;

    /// <summary>
    /// Executes the deferred callback if the guard has not been dismissed or already disposed.
    /// </summary>
    public void Dispose()
    {
        Action? action = _onDispose;
        _onDispose = null;
        action?.Invoke();
    }
}

/// <summary>
/// A stack-allocated scope guard carrying explicit <typeparamref name="TState"/> to avoid closure allocations.
/// </summary>
/// <typeparam name="TState">The type of state forwarded to the cleanup callback.</typeparam>
[MustUse("A ScopeGuard must be bound to a `using var` declaration so it runs on scope exit.")]
public ref struct ScopeGuard<TState> : IDisposable
{
    private TState _state;
    private Action<TState>? _onDispose;

    internal ScopeGuard(TState state, Action<TState> onDispose)
    {
        _state = state;
        _onDispose = onDispose;
    }

    /// <summary>
    /// Gets a value indicating whether this guard is still active and will run on disposal.
    /// </summary>
    public readonly bool IsActive => _onDispose is not null;

    /// <summary>
    /// Disarms the guard so that disposing it becomes a no-op.
    /// </summary>
    public void Dismiss()
    {
        _onDispose = null;
        _state = default!;
    }

    /// <summary>
    /// Executes the deferred callback with the captured state if the guard has not been dismissed or already disposed.
    /// </summary>
    public void Dispose()
    {
        Action<TState>? action = _onDispose;
        TState state = _state;
        _onDispose = null;
        _state = default!;
        action?.Invoke(state);
    }
}
