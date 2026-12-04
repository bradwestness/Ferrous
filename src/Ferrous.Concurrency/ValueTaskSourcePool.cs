using System.Diagnostics.CodeAnalysis;

namespace Ferrous.Concurrency;

/// <summary>
/// A bounded, zero-allocation steady-state pool of <see cref="PooledValueTaskSource"/> instances.
/// Use an isolated pool instance per subsystem (or per deterministic simulation world) to bound memory
/// and avoid shared static state across tests.
/// </summary>
public sealed class ValueTaskSourcePool
{
    /// <summary>Default maximum number of retained sources in a pool.</summary>
    public const int DefaultMaxCapacity = 128;

    private readonly Lock _gate = new();
    private readonly PooledValueTaskSource?[] _items;
    private int _count;

    /// <summary>
    /// Initializes a new bounded <see cref="ValueTaskSourcePool"/>.
    /// </summary>
    /// <param name="maxCapacity">Maximum number of idle sources to retain in the pool.</param>
    public ValueTaskSourcePool(int maxCapacity = DefaultMaxCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCapacity);
        _items = maxCapacity == 0 ? [] : new PooledValueTaskSource?[maxCapacity];
    }

    /// <summary>Gets the default process-wide bounded shared pool.</summary>
    [SuppressMessage("Design", "FE0501", Justification = "ValueTaskSourcePool is fully synchronized internally via Lock.")]
    public static ValueTaskSourcePool Shared { get; } = new(DefaultMaxCapacity);

    /// <summary>Gets the maximum number of idle sources retained by this pool.</summary>
    public int MaxCapacity => _items.Length;

    /// <summary>Gets the current number of idle sources stored in this pool.</summary>
    public int PooledCount
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>
    /// Rents a <see cref="PooledValueTaskSource"/> from this pool (or allocates one if empty).
    /// </summary>
    /// <param name="runContinuationsAsynchronously">
    /// Whether continuations should be forced to run asynchronously (defaults to <see langword="true"/>).
    /// </param>
    /// <returns>An active <see cref="PooledValueTaskSource"/> ready for a single await.</returns>
    public PooledValueTaskSource Rent(bool runContinuationsAsynchronously = true)
    {
        PooledValueTaskSource? source = null;
        lock (_gate)
        {
            if (_count > 0)
            {
                _count--;
                source = _items[_count];
                _items[_count] = null;
            }
        }

        source ??= new PooledValueTaskSource(this);
        source.Activate(runContinuationsAsynchronously);
        return source;
    }

    /// <summary>Removes all idle instances currently cached in this pool.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_items, 0, _count);
            _count = 0;
        }
    }

    internal void Return(PooledValueTaskSource source)
    {
        lock (_gate)
        {
            if (_count < _items.Length)
            {
                _items[_count] = source;
                _count++;
            }
        }
    }
}

/// <summary>
/// A bounded, zero-allocation steady-state pool of <see cref="PooledValueTaskSource{T}"/> instances.
/// Use an isolated pool instance per subsystem (or per deterministic simulation world) to bound memory
/// and avoid shared static state across tests.
/// </summary>
/// <typeparam name="T">The result type produced by pooled sources.</typeparam>
public sealed class ValueTaskSourcePool<T>
{
    /// <summary>Default maximum number of retained sources in a pool.</summary>
    public const int DefaultMaxCapacity = 128;

    private readonly Lock _gate = new();
    private readonly PooledValueTaskSource<T>?[] _items;
    private int _count;

    /// <summary>
    /// Initializes a new bounded <see cref="ValueTaskSourcePool{T}"/>.
    /// </summary>
    /// <param name="maxCapacity">Maximum number of idle sources to retain in the pool.</param>
    public ValueTaskSourcePool(int maxCapacity = DefaultMaxCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCapacity);
        _items = maxCapacity == 0 ? [] : new PooledValueTaskSource<T>?[maxCapacity];
    }

    /// <summary>Gets the default process-wide bounded shared pool for <typeparamref name="T"/>.</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Mirrors System.Buffers.ArrayPool<T>.Shared convention.")]
    [SuppressMessage("Design", "FE0501", Justification = "ValueTaskSourcePool<T> is fully synchronized internally via Lock.")]
    public static ValueTaskSourcePool<T> Shared { get; } = new(DefaultMaxCapacity);

    /// <summary>Gets the maximum number of idle sources retained by this pool.</summary>
    public int MaxCapacity => _items.Length;

    /// <summary>Gets the current number of idle sources stored in this pool.</summary>
    public int PooledCount
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>
    /// Rents a <see cref="PooledValueTaskSource{T}"/> from this pool (or allocates one if empty).
    /// </summary>
    /// <param name="runContinuationsAsynchronously">
    /// Whether continuations should be forced to run asynchronously (defaults to <see langword="true"/>).
    /// </param>
    /// <returns>An active <see cref="PooledValueTaskSource{T}"/> ready for a single await.</returns>
    public PooledValueTaskSource<T> Rent(bool runContinuationsAsynchronously = true)
    {
        PooledValueTaskSource<T>? source = null;
        lock (_gate)
        {
            if (_count > 0)
            {
                _count--;
                source = _items[_count];
                _items[_count] = null;
            }
        }

        source ??= new PooledValueTaskSource<T>(this);
        source.Activate(runContinuationsAsynchronously);
        return source;
    }

    /// <summary>Removes all idle instances currently cached in this pool.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_items, 0, _count);
            _count = 0;
        }
    }

    internal void Return(PooledValueTaskSource<T> source)
    {
        lock (_gate)
        {
            if (_count < _items.Length)
            {
                _items[_count] = source;
                _count++;
            }
        }
    }
}
