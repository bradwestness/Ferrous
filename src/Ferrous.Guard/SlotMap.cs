using System.Diagnostics.CodeAnalysis;

namespace Ferrous.Guard;

/// <summary>
/// A generational handle table inspired by Rust's <c>slotmap</c>: O(1) insert, lookup, in-place
/// <see langword="ref"/> access, and individual removal backed by a flat contiguous array and an
/// intrusive freelist—with zero steady-state allocations and ABA-proof <see cref="SlotKey"/> handles.
/// </summary>
/// <remarks>
/// <para>
/// Unlike <see cref="NativeArena"/> (bulk reset of variable-sized unmanaged data) and
/// <see cref="NativeSlabPool"/> (fixed-size raw byte blocks), <see cref="SlotMap{T}"/> manages
/// individually inserted and removed typed values (managed or unmanaged) without hashing overhead
/// or stale-handle aliasing.
/// </para>
/// <para>
/// <see cref="SlotMap{T}"/> is <see cref="ThreadConfinedAttribute"/> for lock-free single-writer speed;
/// wrap it in <c>Mutex&lt;SlotMap&lt;T&gt;&gt;</c> or <c>AsyncMutex&lt;SlotMap&lt;T&gt;&gt;</c> when sharing across threads.
/// </para>
/// </remarks>
/// <typeparam name="T">The stored element type.</typeparam>
[ThreadConfined]
public sealed class SlotMap<T>
{
    private readonly ulong _mapId;
    private readonly bool _allowGrowth;
    private Slot[] _slots;
    private int _allocated;
    private int _freeHead = -1;
    private int _count;
    private int _version;

    /// <summary>
    /// Initializes a new <see cref="SlotMap{T}"/> with the specified <paramref name="initialCapacity"/>.
    /// </summary>
    /// <param name="initialCapacity">Initial number of pre-allocated slots (must be greater than 0).</param>
    /// <param name="allowGrowth">
    /// Whether the backing array may double in size when full (defaults to <see langword="true"/>).
    /// Set to <see langword="false"/> for strictly bounded, zero-allocation steady-state capacity.
    /// </param>
    public SlotMap(int initialCapacity = 16, bool allowGrowth = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(initialCapacity, 0);

        _mapId = SlotMapIdentity.Next();
        _allowGrowth = allowGrowth;
        _slots = new Slot[initialCapacity];
    }

    /// <summary>Gets the process-unique identifier for this map instance.</summary>
    public ulong MapId => _mapId;

    /// <summary>Gets the number of live entries currently stored in this map.</summary>
    public int Count => _count;

    /// <summary>Gets the current slot capacity of the backing array.</summary>
    public int Capacity => _slots.Length;

    /// <summary>Gets a value indicating whether the map may grow beyond its initial capacity.</summary>
    public bool AllowGrowth => _allowGrowth;

    /// <summary>
    /// Inserts <paramref name="value"/> in O(1) and returns a generational <see cref="SlotKey"/>.
    /// </summary>
    /// <param name="value">The value to store.</param>
    /// <returns>The <see cref="SlotKey"/> identifying the inserted entry.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <see cref="AllowGrowth"/> is <see langword="false"/> and the map is full.
    /// </exception>
    public SlotKey Insert(T value)
    {
        if (!TryInsert(value, out SlotKey key))
        {
            throw new InvalidOperationException($"SlotMap capacity ({_slots.Length}) exhausted and growth is disabled.");
        }

        return key;
    }

    /// <summary>
    /// Attempts to insert <paramref name="value"/> in O(1) without throwing when bounded capacity is full.
    /// </summary>
    /// <param name="value">The value to store.</param>
    /// <param name="key">When this method returns <see langword="true"/>, the assigned <see cref="SlotKey"/>.</param>
    /// <returns><see langword="true"/> if inserted; <see langword="false"/> if bounded capacity is exhausted.</returns>
    public bool TryInsert(T value, out SlotKey key)
    {
        int index;
        if (_freeHead >= 0)
        {
            index = _freeHead;
            _freeHead = _slots[index].NextFree;
        }
        else
        {
            if (_allocated == _slots.Length)
            {
                if (!_allowGrowth)
                {
                    key = default;
                    return false;
                }

                Grow();
            }

            index = _allocated++;
            _slots[index].Generation = 1;
        }

        ref Slot slot = ref _slots[index];
        slot.Value = value;
        slot.NextFree = -1;
        slot.Occupied = true;
        _count++;
        _version++;

        key = new SlotKey(_mapId, index, slot.Generation);
        return true;
    }

    /// <summary>Checks in O(1) whether <paramref name="key"/> refers to a live entry in this map.</summary>
    /// <param name="key">The key to validate.</param>
    /// <returns><see langword="true"/> if the key is live; otherwise <see langword="false"/>.</returns>
    public bool ContainsKey(SlotKey key)
    {
        return key.MapId == _mapId
            && key.Generation != 0
            && key.Index >= 0
            && key.Index < _allocated
            && _slots[key.Index].Occupied
            && _slots[key.Index].Generation == key.Generation;
    }

    /// <summary>Attempts to retrieve the value associated with <paramref name="key"/> in O(1).</summary>
    /// <param name="key">The key to look up.</param>
    /// <param name="value">When this method returns <see langword="true"/>, the stored value.</param>
    /// <returns><see langword="true"/> if <paramref name="key"/> is live; otherwise <see langword="false"/>.</returns>
    public bool TryGet(SlotKey key, [MaybeNullWhen(false)] out T value)
    {
        if (!ContainsKey(key))
        {
            value = default;
            return false;
        }

        value = _slots[key.Index].Value;
        return true;
    }

    /// <summary>
    /// Returns a mutable reference to the entry identified by <paramref name="key"/> after validating
    /// map identity, index bounds, occupancy, and generation.
    /// </summary>
    /// <remarks>
    /// Do not retain the returned <see langword="ref"/> across mutating calls (<see cref="Insert"/>,
    /// <see cref="TryInsert"/>, <see cref="Remove"/>, <see cref="TryRemove"/>, <see cref="Clear"/>):
    /// resizing the backing array when <see cref="AllowGrowth"/> is <see langword="true"/> orphans the
    /// previous storage array, and removing or clearing the slot invalidates it.
    /// </remarks>
    /// <param name="key">The key to resolve.</param>
    /// <returns>A mutable <see langword="ref"/> to the stored entry.</returns>
    /// <exception cref="InvalidOperationException">Thrown if <paramref name="key"/> is null, belongs to another map, or is stale.</exception>
    public ref T GetRef(SlotKey key)
    {
        ValidateKeyOrThrow(key);
        return ref _slots[key.Index].Value;
    }

    /// <summary>
    /// Returns a read-only reference to the entry identified by <paramref name="key"/>.
    /// </summary>
    /// <remarks>
    /// Do not retain the returned <see langword="ref readonly"/> across mutating calls that may resize
    /// the backing array or remove/clear the slot.
    /// </remarks>
    /// <param name="key">The key to resolve.</param>
    /// <returns>A <see langword="ref readonly"/> reference to the stored entry.</returns>
    public ref readonly T GetReadOnlyRef(SlotKey key)
    {
        ValidateKeyOrThrow(key);
        return ref _slots[key.Index].Value;
    }

    /// <summary>
    /// Removes the entry identified by <paramref name="key"/> in O(1), clears its stored reference,
    /// bumps the slot's generation so <paramref name="key"/> can never match a future entry, and returns the removed value.
    /// </summary>
    /// <param name="key">The key to remove.</param>
    /// <param name="value">When this method returns <see langword="true"/>, the removed value.</param>
    /// <returns><see langword="true"/> if the entry was live and removed; otherwise <see langword="false"/>.</returns>
    public bool TryRemove(SlotKey key, [MaybeNullWhen(false)] out T value)
    {
        if (!ContainsKey(key))
        {
            value = default;
            return false;
        }

        ref Slot slot = ref _slots[key.Index];
        value = slot.Value;
        ulong nextGen = checked(slot.Generation + 1);
        slot = new Slot { Generation = nextGen, NextFree = _freeHead, Occupied = false };
        _freeHead = key.Index;
        _count--;
        _version++;
        return true;
    }

    /// <summary>Removes the entry identified by <paramref name="key"/> if live.</summary>
    /// <param name="key">The key to remove.</param>
    /// <returns><see langword="true"/> if removed; otherwise <see langword="false"/>.</returns>
    public bool Remove(SlotKey key)
    {
        return TryRemove(key, out _);
    }

    /// <summary>
    /// Removes all live entries, releases their stored references, and bumps the generation of every
    /// occupied slot so all previously issued <see cref="SlotKey"/> values become stale immediately.
    /// </summary>
    public void Clear()
    {
        _version++;
        if (_count == 0)
        {
            return;
        }

        for (int i = 0; i < _allocated; i++)
        {
            ref Slot slot = ref _slots[i];
            if (slot.Occupied)
            {
                ulong nextGen = checked(slot.Generation + 1);
                slot = new Slot { Generation = nextGen, NextFree = _freeHead, Occupied = false };
                _freeHead = i;
            }
        }

        _count = 0;
    }

    /// <summary>Returns a zero-allocation struct enumerator over all live <see cref="KeyValuePair{TKey, TValue}"/> entries.</summary>
    /// <returns>A value-type <see cref="Enumerator"/> over live entries.</returns>
    public Enumerator GetEnumerator() => new(this);

    private void Grow()
    {
        if (_slots.Length == Array.MaxLength)
        {
            throw new InvalidOperationException("SlotMap has reached maximum array capacity.");
        }

        int newCapacity = checked((int)Math.Min(checked((uint)_slots.Length) * 2U, (uint)Array.MaxLength));
        Array.Resize(ref _slots, newCapacity);
    }

    private void ValidateKeyOrThrow(SlotKey key)
    {
        if (key.IsNull)
        {
            throw new InvalidOperationException("Cannot dereference a default (null) SlotKey.");
        }

        if (key.MapId != _mapId)
        {
            throw new InvalidOperationException(
                $"Cross-map SlotKey mismatch: key belongs to SlotMap #{key.MapId}, not SlotMap #{_mapId}.");
        }

        if (key.Index < 0 || key.Index >= _allocated
            || !_slots[key.Index].Occupied
            || _slots[key.Index].Generation != key.Generation)
        {
            throw new InvalidOperationException(
                $"Stale SlotKey: slot {key.Index} (generation {key.Generation}) is no longer occupied.");
        }
    }

    private struct Slot
    {
        public T Value;
        public ulong Generation;
        public int NextFree;
        public bool Occupied;
    }

    /// <summary>Zero-allocation value-type enumerator over live <see cref="SlotMap{T}"/> entries.</summary>
    public struct Enumerator
    {
        private readonly SlotMap<T>? _map;
        private readonly int _version;
        private int _index;
        private KeyValuePair<SlotKey, T> _current;

        internal Enumerator(SlotMap<T> map)
        {
            _map = map;
            _version = map._version;
            _index = -1;
            _current = default;
        }

        /// <summary>Gets the current live <see cref="KeyValuePair{TKey, TValue}"/> entry.</summary>
        public readonly KeyValuePair<SlotKey, T> Current => _current;

        /// <summary>Advances the enumerator to the next live slot.</summary>
        /// <returns><see langword="true"/> if another live entry was found; otherwise <see langword="false"/>.</returns>
        /// <exception cref="InvalidOperationException">Thrown if the <see cref="SlotMap{T}"/> was modified during enumeration.</exception>
        public bool MoveNext()
        {
            if (_map is null)
            {
                return false;
            }

            if (_version != _map._version)
            {
                throw new InvalidOperationException("SlotMap was modified; enumeration operation may not execute.");
            }

            while (_index + 1 < _map._allocated)
            {
                _index++;
                ref readonly Slot slot = ref _map._slots[_index];
                if (slot.Occupied)
                {
                    _current = new KeyValuePair<SlotKey, T>(
                        new SlotKey(_map._mapId, _index, slot.Generation),
                        slot.Value);
                    return true;
                }
            }

            _index = _map._allocated;
            _current = default;
            return false;
        }
    }
}
