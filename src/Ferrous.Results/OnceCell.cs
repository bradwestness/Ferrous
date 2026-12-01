using System.Diagnostics.CodeAnalysis;

namespace Ferrous.Results;

/// <summary>
/// A zero-lock, zero-heap-wrapper single-threaded write-once cell inspired by Rust's
/// <c>std::cell::OnceCell&lt;T&gt;</c>. Marked <c>[ThreadConfined]</c> so <c>FE0500</c> prevents
/// accidental cross-thread sharing at compile time (use <c>OnceLock&lt;T&gt;</c> for multi-threaded sharing).
/// </summary>
/// <typeparam name="T">The stored value type.</typeparam>
[ThreadConfined]
public struct OnceCell<T>
{
    private T? _value;
    private bool _isInitialized;

    /// <summary>Gets a value indicating whether this cell has been initialized.</summary>
    public readonly bool IsInitialized => _isInitialized;

    /// <summary>Attempts to read the initialized value without invoking a factory.</summary>
    /// <param name="value">The stored value when this method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if initialized; otherwise <see langword="false"/>.</returns>
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.NullForgivingOperator, Justification = "_value is guaranteed initialized when _isInitialized is true.")]
    public readonly bool TryGet([MaybeNullWhen(false)] out T value)
    {
        if (_isInitialized)
        {
            value = _value!;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Returns the initialized value as <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if uninitialized.</summary>
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.NullForgivingOperator, Justification = "_value is guaranteed initialized when _isInitialized is true.")]
    public readonly Option<T> Get() => _isInitialized ? Option<T>.Some(_value!) : Option<T>.None;

    /// <summary>
    /// Attempts to initialize the cell with <paramref name="value"/>.
    /// Returns <see langword="false"/> without overwriting if already initialized.
    /// </summary>
    /// <param name="value">The value to store.</param>
    public bool TrySet(T value)
    {
        if (_isInitialized)
        {
            return false;
        }

        _value = value;
        _isInitialized = true;
        return true;
    }

    /// <summary>Returns the initialized value, invoking <paramref name="factory"/> at most once if uninitialized.</summary>
    /// <param name="factory">The initialization delegate invoked when uninitialized.</param>
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.NullForgivingOperator, Justification = "_value is guaranteed initialized when _isInitialized is true.")]
    public T GetOrInit(Func<T> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (!_isInitialized)
        {
            _value = factory();
            _isInitialized = true;
        }

        return _value!;
    }

    /// <summary>
    /// Returns the initialized value, invoking stateless <paramref name="factory"/> with <paramref name="state"/>
    /// at most once if uninitialized (avoiding closure allocations).
    /// </summary>
    /// <typeparam name="TState">The state passed to <paramref name="factory"/>.</typeparam>
    /// <param name="state">The state forwarded to <paramref name="factory"/>.</param>
    /// <param name="factory">The stateless initialization delegate.</param>
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.NullForgivingOperator, Justification = "_value is guaranteed initialized when _isInitialized is true.")]
    public T GetOrInit<TState>(TState state, Func<TState, T> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (!_isInitialized)
        {
            _value = factory(state);
            _isInitialized = true;
        }

        return _value!;
    }

    /// <summary>
    /// Moves the value out of the cell, leaving it uninitialized (Rust's <c>OnceCell::take</c>).
    /// </summary>
    /// <returns><see cref="Option{T}.Some"/> containing the previous value, or <see cref="Option{T}.None"/> if uninitialized.</returns>
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.NullForgivingOperator, Justification = "_value is guaranteed initialized when _isInitialized is true.")]
    public Option<T> Take()
    {
        if (!_isInitialized)
        {
            return Option<T>.None;
        }

        T value = _value!;
        _value = default;
        _isInitialized = false;
        return Option<T>.Some(value);
    }
}
