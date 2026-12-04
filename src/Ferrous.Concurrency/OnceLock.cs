#pragma warning disable FE0406 // _value is guaranteed initialized when _initialized == 1
using System.Diagnostics.CodeAnalysis;

namespace Ferrous.Concurrency;

/// <summary>
/// A thread-safe write-once synchronization cell inspired by Rust's <c>std::sync::OnceLock&lt;T&gt;</c>.
/// Safe to store in <c>static readonly</c> fields without triggering <c>FE0501</c>.
/// </summary>
/// <typeparam name="T">The stored value type.</typeparam>
public sealed class OnceLock<T>
{
    private readonly Lock _gate = new();
    private T? _value;
    private int _initialized;
    private bool _initializing;

    /// <summary>Gets a value indicating whether the cell has been initialized.</summary>
    public bool IsInitialized => Volatile.Read(ref _initialized) == 1;

    /// <summary>Attempts to read the initialized value without blocking.</summary>
    public bool TryGet([MaybeNullWhen(false)] out T value)
    {
        if (Volatile.Read(ref _initialized) == 1)
        {
            value = _value!;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Attempts to initialize the cell with <paramref name="value"/>. Returns <see langword="false"/> if already initialized.</summary>
    public bool TrySet(T value)
    {
        if (Volatile.Read(ref _initialized) == 1)
        {
            return false;
        }

        lock (_gate)
        {
            if (_initializing)
            {
                throw new InvalidOperationException("OnceLock<T> cannot be re-entrantly initialized from inside its own initialization factory.");
            }

            if (_initialized == 1)
            {
                return false;
            }

            _value = value;
            Volatile.Write(ref _initialized, 1);
            return true;
        }
    }

    /// <summary>Returns the initialized value, invoking <paramref name="factory"/> at most once if uninitialized.</summary>
    public T GetOrInit(Func<T> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (Volatile.Read(ref _initialized) == 1)
        {
            return _value!;
        }

        lock (_gate)
        {
            if (_initializing)
            {
                throw new InvalidOperationException("OnceLock<T> cannot be re-entrantly initialized from inside its own initialization factory.");
            }

            if (_initialized == 0)
            {
                _initializing = true;
                T created;
                try
                {
                    created = factory();
                }
                finally
                {
                    _initializing = false;
                }

                _value = created;
                Volatile.Write(ref _initialized, 1);
            }

            return _value!;
        }
    }
}

/// <summary>
/// A thread-safe lazily initialized value inspired by Rust's <c>std::sync::LazyLock&lt;T&gt;</c>.
/// Safe to store in <c>static readonly</c> fields without triggering <c>FE0501</c>.
/// </summary>
/// <typeparam name="T">The stored value type.</typeparam>
public sealed class LazyLock<T>
{
    private readonly OnceLock<T> _once = new();
    private Func<T>? _factory;

    /// <summary>Initializes a new <see cref="LazyLock{T}"/> with the given <paramref name="factory"/>.</summary>
    public LazyLock(Func<T> factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <summary>Gets a value indicating whether the value has been initialized.</summary>
    public bool IsInitialized => _once.IsInitialized;

    /// <summary>Gets the lazily initialized value.</summary>
    public T Value => _once.GetOrInit(() =>
    {
        Func<T> factory = _factory ?? throw new InvalidOperationException("LazyLock<T> factory has already been consumed.");
        T value = factory();
        _factory = null;
        return value;
    });
}
