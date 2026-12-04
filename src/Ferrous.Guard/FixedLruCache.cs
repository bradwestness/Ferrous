using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace Ferrous.Guard;

/// <summary>
/// A fixed-capacity, zero-allocation exact O(1) Least Recently Used (LRU) cache backed by flat
/// pre-allocated arrays (an open-chained index table and an array-index doubly-linked recency list).
/// </summary>
/// <remarks>
/// <para>
/// After construction, <see cref="TryGet"/>, <see cref="TryPeek"/>, <see cref="Set(TKey, TValue)"/>,
/// <see cref="TryRemove"/>, and <see cref="Clear"/> allocate zero managed bytes.
/// </para>
/// <para>
/// <see cref="FixedLruCache{TKey, TValue}"/> is <see cref="ThreadConfinedAttribute"/> for lock-free
/// single-writer speed. For concurrent multi-threaded reads with lock-free hits, use
/// <c>ConcurrentClockCache&lt;TKey, TValue&gt;</c> in <c>Ferrous.Concurrency</c>, or wrap this cache in
/// <c>Mutex&lt;T&gt;</c>.
/// </para>
/// </remarks>
/// <typeparam name="TKey">The cache key type.</typeparam>
/// <typeparam name="TValue">The cache value type.</typeparam>
[ThreadConfined]
public sealed class FixedLruCache<TKey, TValue>
    where TKey : notnull
{
    private static readonly bool KeyCanBeNull = default(TKey) is null;

    private readonly Entry[] _entries;
    private readonly int[] _buckets;
    private readonly int _bucketMask;
    private readonly IEqualityComparer<TKey> _comparer;
    private int _head = -1;
    private int _tail = -1;
    private int _count;
    private int _allocated;
    private int _freeHead = -1;

    /// <summary>
    /// Initializes a new <see cref="FixedLruCache{TKey, TValue}"/> with exact <paramref name="capacity"/>.
    /// </summary>
    /// <param name="capacity">Maximum number of entries retained before evicting the least recently used entry (must be greater than 0).</param>
    /// <param name="comparer">Optional key equality comparer (defaults to <see cref="EqualityComparer{T}.Default"/>).</param>
    public FixedLruCache(int capacity, IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(capacity, 0);

        _entries = new Entry[capacity];
        int bucketCount = ComputeBucketCount(capacity);
        _buckets = new int[bucketCount];
        _bucketMask = bucketCount - 1;
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
    }

    /// <summary>Gets the maximum number of entries this cache can hold.</summary>
    public int Capacity => _entries.Length;

    /// <summary>Gets the number of entries currently stored in this cache.</summary>
    public int Count => _count;

    /// <summary>
    /// Looks up <paramref name="key"/> and, if present, promotes it to most-recently-used.
    /// </summary>
    /// <param name="key">The key to look up.</param>
    /// <param name="value">When this method returns <see langword="true"/>, the cached value.</param>
    /// <returns><see langword="true"/> if <paramref name="key"/> was found; otherwise <see langword="false"/>.</returns>
    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        ThrowIfKeyNull(key);
        int hash = _comparer.GetHashCode(key);
        int idx = FindEntryIndex(key, hash);
        if (idx < 0)
        {
            value = default;
            return false;
        }

        MoveToHead(idx);
        value = _entries[idx].Value;
        return true;
    }

    /// <summary>
    /// Looks up <paramref name="key"/> without modifying recency order.
    /// </summary>
    /// <param name="key">The key to inspect.</param>
    /// <param name="value">When this method returns <see langword="true"/>, the cached value.</param>
    /// <returns><see langword="true"/> if <paramref name="key"/> was found; otherwise <see langword="false"/>.</returns>
    public bool TryPeek(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        ThrowIfKeyNull(key);
        int hash = _comparer.GetHashCode(key);
        int idx = FindEntryIndex(key, hash);
        if (idx < 0)
        {
            value = default;
            return false;
        }

        value = _entries[idx].Value;
        return true;
    }

    /// <summary>
    /// Determines whether <paramref name="key"/> exists in the cache without altering recency order.
    /// </summary>
    /// <param name="key">The key to check.</param>
    /// <returns><see langword="true"/> if present; otherwise <see langword="false"/>.</returns>
    public bool ContainsKey(TKey key)
    {
        ThrowIfKeyNull(key);
        int hash = _comparer.GetHashCode(key);
        return FindEntryIndex(key, hash) >= 0;
    }

    /// <summary>
    /// Inserts or updates <paramref name="key"/> as most-recently-used, evicting the least recently used
    /// entry if the cache is already at <see cref="Capacity"/>.
    /// </summary>
    /// <param name="key">The key to store.</param>
    /// <param name="value">The value to associate with <paramref name="key"/>.</param>
    public void Set(TKey key, TValue value)
    {
        _ = Set(key, value, out _, out _);
    }

    /// <summary>
    /// Inserts or updates <paramref name="key"/> as most-recently-used, returning any evicted entry
    /// by value with zero heap allocation so callers can dispose or recycle pooled resources.
    /// </summary>
    /// <param name="key">The key to store.</param>
    /// <param name="value">The value to associate with <paramref name="key"/>.</param>
    /// <param name="evictedKey">When this method returns <see langword="true"/>, the evicted key.</param>
    /// <param name="evictedValue">When this method returns <see langword="true"/>, the evicted value.</param>
    /// <returns>
    /// <see langword="true"/> if an existing least-recently-used entry was evicted to make room;
    /// <see langword="false"/> if the key was updated in place or placed into a free slot.
    /// </returns>
    public bool Set(
        TKey key,
        TValue value,
        [MaybeNullWhen(false)] out TKey evictedKey,
        [MaybeNullWhen(false)] out TValue evictedValue)
    {
        ThrowIfKeyNull(key);
        int hash = _comparer.GetHashCode(key);
        int existing = FindEntryIndex(key, hash);
        if (existing >= 0)
        {
            _entries[existing].Value = value;
            MoveToHead(existing);
            evictedKey = default;
            evictedValue = default;
            return false;
        }

        int slot;
        bool evicted = false;
        evictedKey = default;
        evictedValue = default;

        if (_count == _entries.Length)
        {
            slot = _tail;
            evicted = true;
            evictedKey = _entries[slot].Key;
            evictedValue = _entries[slot].Value;
            UnlinkFromBucket(slot);
            UnlinkFromLru(slot);
            _count--;
        }
        else if (_freeHead >= 0)
        {
            slot = _freeHead;
            _freeHead = _entries[slot].Next;
        }
        else
        {
            slot = _allocated++;
        }

        ref Entry entry = ref _entries[slot];
        entry.Key = key;
        entry.Value = value;
        entry.HashCode = hash;

        LinkIntoBucket(slot, hash);
        LinkAtHead(slot);
        _count++;
        return evicted;
    }

    /// <summary>
    /// Removes <paramref name="key"/> from the cache and releases its references.
    /// </summary>
    /// <param name="key">The key to remove.</param>
    /// <param name="value">When this method returns <see langword="true"/>, the removed value.</param>
    /// <returns><see langword="true"/> if <paramref name="key"/> was present and removed; otherwise <see langword="false"/>.</returns>
    public bool TryRemove(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        ThrowIfKeyNull(key);
        int hash = _comparer.GetHashCode(key);
        int idx = FindEntryIndex(key, hash);
        if (idx < 0)
        {
            value = default;
            return false;
        }

        value = _entries[idx].Value;
        UnlinkFromBucket(idx);
        UnlinkFromLru(idx);
        _entries[idx] = default;
        _entries[idx].Next = _freeHead;
        _freeHead = idx;
        _count--;
        return true;
    }

    /// <summary>Removes all entries from the cache and clears stored references.</summary>
    public void Clear()
    {
        if (_allocated > 0)
        {
            Array.Clear(_entries, 0, _allocated);
            Array.Clear(_buckets, 0, _buckets.Length);
        }

        _head = -1;
        _tail = -1;
        _count = 0;
        _allocated = 0;
        _freeHead = -1;
    }

    private static void ThrowIfKeyNull(TKey key)
    {
        if (KeyCanBeNull && key is null)
        {
            ArgumentNullException.ThrowIfNull(key);
        }
    }

    private int FindEntryIndex(TKey key, int hash)
    {
        int bucket = hash & _bucketMask;
        int current = _buckets[bucket] - 1;
        int steps = 0;
        while (current >= 0)
        {
            if (++steps > _entries.Length)
            {
                throw new InvalidOperationException("Concurrent or re-entrant modification detected in FixedLruCache.");
            }

            ref Entry entry = ref _entries[current];
            if (entry.HashCode == hash && _comparer.Equals(entry.Key, key))
            {
                return current;
            }

            current = entry.HashNextPlusOne - 1;
        }

        return -1;
    }

    private void LinkIntoBucket(int index, int hash)
    {
        int bucket = hash & _bucketMask;
        _entries[index].HashNextPlusOne = _buckets[bucket];
        _buckets[bucket] = index + 1;
    }

    private void UnlinkFromBucket(int index)
    {
        int bucket = _entries[index].HashCode & _bucketMask;
        int current = _buckets[bucket] - 1;
        int prev = -1;
        while (current >= 0)
        {
            if (current == index)
            {
                if (prev < 0)
                {
                    _buckets[bucket] = _entries[current].HashNextPlusOne;
                }
                else
                {
                    _entries[prev].HashNextPlusOne = _entries[current].HashNextPlusOne;
                }

                _entries[current].HashNextPlusOne = 0;
                return;
            }

            prev = current;
            current = _entries[current].HashNextPlusOne - 1;
        }
    }

    private void LinkAtHead(int index)
    {
        _entries[index].Prev = -1;
        _entries[index].Next = _head;

        if (_head >= 0)
        {
            _entries[_head].Prev = index;
        }
        else
        {
            _tail = index;
        }

        _head = index;
    }

    private void UnlinkFromLru(int index)
    {
        int prev = _entries[index].Prev;
        int next = _entries[index].Next;

        if (prev >= 0)
        {
            _entries[prev].Next = next;
        }
        else
        {
            _head = next;
        }

        if (next >= 0)
        {
            _entries[next].Prev = prev;
        }
        else
        {
            _tail = prev;
        }

        _entries[index].Prev = -1;
        _entries[index].Next = -1;
    }

    private void MoveToHead(int index)
    {
        if (index == _head)
        {
            return;
        }

        UnlinkFromLru(index);
        LinkAtHead(index);
    }

    private static int ComputeBucketCount(int capacity)
    {
        ulong doubled = checked((ulong)capacity * 2UL);
        if (doubled > (ulong)(1 << 30))
        {
            return 1 << 30;
        }

        uint pow2 = BitOperations.RoundUpToPowerOf2(checked((uint)Math.Max(2UL, doubled)));
        return checked((int)pow2);
    }

    private struct Entry
    {
        public TKey Key;
        public TValue Value;
        public int HashCode;
        public int HashNextPlusOne;
        public int Prev;
        public int Next;
    }
}
