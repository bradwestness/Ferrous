using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace Ferrous.Concurrency;

/// <summary>
/// A bounded, zero-allocation concurrent cache using sharded open-addressed CLOCK (second-chance)
/// eviction with lock-free, seqlock-validated reads.
/// </summary>
/// <remarks>
/// <para>
/// Unlike strict LRU—which must splice a shared doubly-linked list on every read—<see cref="TryGet"/>
/// performs a lock-free linear probe validated by a per-shard seqlock sequence counter (guaranteeing
/// tear-free reads even for multi-word value structs) and lazily flips a single referenced bit only
/// when it is currently zero. Writes and evictions lock only a single shard and use backward-shift
/// deletion so zero tombstones accumulate and zero heap allocations occur after construction.
/// </para>
/// <para>
/// For single-threaded exact O(1) LRU semantics, use <c>FixedLruCache&lt;TKey, TValue&gt;</c> in
/// <c>Ferrous.Guard</c>. For TTL expiration, stampede protection, or distributed L2 caching, use a
/// full caching framework.
/// </para>
/// </remarks>
/// <typeparam name="TKey">The cache key type.</typeparam>
/// <typeparam name="TValue">The cache value type.</typeparam>
public sealed class ConcurrentClockCache<TKey, TValue>
    where TKey : notnull
{
    private static readonly bool KeyCanBeNull = default(TKey) is null;

    private readonly ClockCacheShard<TKey, TValue>[] _shards;
    private readonly int _shardMask;
    private readonly int _shardShift;
    private readonly int _capacity;
    private readonly IEqualityComparer<TKey> _comparer;

    /// <summary>
    /// Initializes a new <see cref="ConcurrentClockCache{TKey, TValue}"/> with exact total
    /// <paramref name="capacity"/> partitioned across <paramref name="shardCount"/> independent shards.
    /// </summary>
    /// <param name="capacity">Total maximum number of entries across all shards (must be greater than 0).</param>
    /// <param name="shardCount">
    /// Optional power-of-two shard count (defaults to a deterministic power of two between 1 and 16 scaled to
    /// <paramref name="capacity"/>). Clamped so every shard holds at least one entry.
    /// </param>
    /// <param name="comparer">Optional key equality comparer (defaults to <see cref="EqualityComparer{T}.Default"/>).</param>
    public ConcurrentClockCache(
        int capacity,
        int? shardCount = null,
        IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(capacity, 0);

        int resolvedShards = ResolveShardCount(capacity, shardCount);
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
        _capacity = capacity;
        _shards = new ClockCacheShard<TKey, TValue>[resolvedShards];
        _shardMask = resolvedShards - 1;
        _shardShift = resolvedShards > 1 ? 32 - BitOperations.Log2(checked((uint)resolvedShards)) : 0;

        int baseCap = capacity / resolvedShards;
        int remainder = capacity % resolvedShards;
        for (int i = 0; i < resolvedShards; i++)
        {
            int shardCap = baseCap + (i < remainder ? 1 : 0);
            _shards[i] = new ClockCacheShard<TKey, TValue>(shardCap, _comparer);
        }
    }

    /// <summary>Gets the exact total capacity across all shards.</summary>
    public int Capacity => _capacity;

    /// <summary>Gets the number of independent shards backing this cache.</summary>
    public int ShardCount => _shards.Length;

    /// <summary>Gets the approximate total number of entries currently stored across all shards.</summary>
    public int Count
    {
        get
        {
            int total = 0;
            for (int i = 0; i < _shards.Length; i++)
            {
                total += _shards[i].Count;
            }

            return total;
        }
    }

    /// <summary>
    /// Performs a lock-free, tear-free lookup for <paramref name="key"/> and lazily marks it as referenced on hit.
    /// </summary>
    /// <param name="key">The key to look up.</param>
    /// <param name="value">When this method returns <see langword="true"/>, the cached value.</param>
    /// <returns><see langword="true"/> if found; otherwise <see langword="false"/>.</returns>
    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        ThrowIfKeyNull(key);
        int mixed = MixHash(_comparer.GetHashCode(key));
        return GetShard(mixed).TryGet(key, mixed, out value);
    }

    /// <summary>
    /// Performs a lock-free, tear-free lookup for <paramref name="key"/> without updating CLOCK recency bits.
    /// </summary>
    /// <param name="key">The key to inspect.</param>
    /// <param name="value">When this method returns <see langword="true"/>, the cached value.</param>
    /// <returns><see langword="true"/> if found; otherwise <see langword="false"/>.</returns>
    public bool TryPeek(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        ThrowIfKeyNull(key);
        int mixed = MixHash(_comparer.GetHashCode(key));
        return GetShard(mixed).TryPeek(key, mixed, out value);
    }

    /// <summary>
    /// Determines whether <paramref name="key"/> is currently present without updating CLOCK recency bits.
    /// </summary>
    /// <param name="key">The key to check.</param>
    /// <returns><see langword="true"/> if present; otherwise <see langword="false"/>.</returns>
    public bool ContainsKey(TKey key)
    {
        return TryPeek(key, out _);
    }

    /// <summary>
    /// Inserts or updates <paramref name="key"/>, evicting an unreferenced entry in the target shard via
    /// CLOCK second-chance if that shard is full.
    /// </summary>
    /// <param name="key">The key to store.</param>
    /// <param name="value">The value to associate with <paramref name="key"/>.</param>
    public void Set(TKey key, TValue value)
    {
        _ = Set(key, value, out _, out _);
    }

    /// <summary>
    /// Inserts or updates <paramref name="key"/>, returning any CLOCK-evicted entry by value with zero
    /// heap allocation so callers can dispose or recycle pooled resources.
    /// </summary>
    /// <param name="key">The key to store.</param>
    /// <param name="value">The value to associate with <paramref name="key"/>.</param>
    /// <param name="evictedKey">When this method returns <see langword="true"/>, the evicted key.</param>
    /// <param name="evictedValue">When this method returns <see langword="true"/>, the evicted value.</param>
    /// <returns>
    /// <see langword="true"/> if an older entry was evicted from the target shard;
    /// <see langword="false"/> if the key was updated in place or stored in a free slot.
    /// </returns>
    public bool Set(
        TKey key,
        TValue value,
        [MaybeNullWhen(false)] out TKey evictedKey,
        [MaybeNullWhen(false)] out TValue evictedValue)
    {
        ThrowIfKeyNull(key);
        int mixed = MixHash(_comparer.GetHashCode(key));
        return GetShard(mixed).Set(key, value, mixed, out evictedKey, out evictedValue);
    }

    /// <summary>
    /// Removes <paramref name="key"/> from its shard and releases its references.
    /// </summary>
    /// <param name="key">The key to remove.</param>
    /// <param name="value">When this method returns <see langword="true"/>, the removed value.</param>
    /// <returns><see langword="true"/> if removed; otherwise <see langword="false"/>.</returns>
    public bool TryRemove(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        ThrowIfKeyNull(key);
        int mixed = MixHash(_comparer.GetHashCode(key));
        return GetShard(mixed).TryRemove(key, mixed, out value);
    }

    /// <summary>Clears all entries across all shards.</summary>
    public void Clear()
    {
        for (int i = 0; i < _shards.Length; i++)
        {
            _shards[i].Clear();
        }
    }

    private static void ThrowIfKeyNull(TKey key)
    {
        if (KeyCanBeNull && key is null)
        {
            ArgumentNullException.ThrowIfNull(key);
        }
    }

    private ClockCacheShard<TKey, TValue> GetShard(int mixedHash)
    {
        int shardIdx = (mixedHash >>> _shardShift) & _shardMask;
        return _shards[shardIdx];
    }

    private static int ResolveShardCount(int capacity, int? shardCount)
    {
        if (shardCount is { } count)
        {
            if (count <= 0 || !BitOperations.IsPow2(count))
            {
                throw new ArgumentOutOfRangeException(nameof(shardCount), "Shard count must be a positive power of two.");
            }

            if (count > capacity)
            {
                throw new ArgumentOutOfRangeException(nameof(shardCount), "Shard count cannot exceed cache capacity.");
            }

            return count;
        }

        if (capacity < 16)
        {
            return 1;
        }

        if (capacity < 64)
        {
            return 4;
        }

        if (capacity < 256)
        {
            return 8;
        }

        return 16;
    }

    private static int MixHash(int hash)
    {
        unchecked
        {
            int x = hash;
            x ^= x >>> 16;
            x *= 0x7FEB352D;
            x ^= x >>> 15;
            x *= unchecked((int)0x846CA68B);
            x ^= x >>> 16;
            return x;
        }
    }
}
