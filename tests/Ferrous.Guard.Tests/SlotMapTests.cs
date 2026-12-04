using Ferrous.Guard;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Guard.Tests;

public sealed class SlotMapTests
{
    [Fact]
    public void InsertLookupMutateRemoveAndStaleGenerationProtection()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SlotMap<int>(0));

        var map = new SlotMap<string>(initialCapacity: 2, allowGrowth: true);
        Assert.Equal(2, map.Capacity);
        Assert.Equal(0, map.Count);
        Assert.True(map.AllowGrowth);

        SlotKey defaultKey = default;
        Assert.True(defaultKey.IsNull);
        Assert.False(map.ContainsKey(defaultKey));
        Assert.False(map.TryGet(defaultKey, out _));
        Assert.Throws<InvalidOperationException>(() => _ = map.GetRef(defaultKey));

        SlotKey k1 = map.Insert("alpha");
        SlotKey k2 = map.Insert("beta");
        // Triggers growth from 2 -> 4 while keeping k1 & k2 valid!
        SlotKey k3 = map.Insert("gamma");
        Assert.Equal(4, map.Capacity);
        Assert.Equal(3, map.Count);

        Assert.True(map.TryGet(k1, out string? v1) && v1 == "alpha");
        Assert.True(map.TryGet(k2, out string? v2) && v2 == "beta");
        Assert.True(map.TryGet(k3, out string? v3) && v3 == "gamma");

        // In-place ref mutation & readonly ref
        map.GetRef(k2) = "beta-updated";
        Assert.Equal("beta-updated", map.GetReadOnlyRef(k2));

        // Remove k2 and re-insert -> reuses slot index of k2 with bumped generation!
        Assert.True(map.TryRemove(k2, out string? removed) && removed == "beta-updated");
        Assert.False(map.Remove(k2)); // double remove is false
        Assert.False(map.ContainsKey(k2));

        SlotKey k4 = map.Insert("delta");
        Assert.Equal(k2.Index, k4.Index);
        Assert.NotEqual(k2.Generation, k4.Generation);
        Assert.NotEqual(k2, k4);
        Assert.True(k2 != k4);
        Assert.False(k2 == k4);

        // Stale k2 must NEVER alias k4!
        Assert.False(map.ContainsKey(k2));
        Assert.False(map.TryGet(k2, out _));
        InvalidOperationException staleEx = Assert.Throws<InvalidOperationException>(() => _ = map.GetRef(k2));
        Assert.Contains("Stale SlotKey", staleEx.Message, StringComparison.Ordinal);
        Assert.Equal("delta", map.GetRef(k4));

        // Equality & GetHashCode on identical key copy
        SlotKey k4Copy = k4;
        Assert.Equal(k4, k4Copy);
        Assert.True(k4 == k4Copy);
        Assert.True(k4.Equals((object)k4Copy));
        Assert.Equal(k4.GetHashCode(), k4Copy.GetHashCode());

        // Zero-alloc struct enumeration sees only live entries
        var seen = new List<string>();
        foreach (KeyValuePair<SlotKey, string> entry in map)
        {
            Assert.True(map.ContainsKey(entry.Key));
            seen.Add(entry.Value);
        }

        Assert.Equal(["alpha", "delta", "gamma"], seen);

        // Clear invalidates every live key immediately
        map.Clear();
        Assert.Equal(0, map.Count);
        Assert.False(map.ContainsKey(k1));
        Assert.False(map.ContainsKey(k3));
        Assert.False(map.ContainsKey(k4));
        Assert.Throws<InvalidOperationException>(() => _ = map.GetReadOnlyRef(k1));
    }

    [Fact]
    public void CrossMapKeyConfusion_AndBoundedCapacityExhaustion()
    {
        var mapA = new SlotMap<int>(initialCapacity: 2, allowGrowth: false);
        var mapB = new SlotMap<int>(initialCapacity: 2, allowGrowth: false);
        Assert.NotEqual(mapA.MapId, mapB.MapId);
        Assert.False(mapA.AllowGrowth);

        SlotKey a1 = mapA.Insert(111);
        SlotKey b1 = mapB.Insert(222);

        // Same index (0) and same generation (1), different MapId -> rejected!
        Assert.NotEqual(a1, b1);
        Assert.False(mapB.ContainsKey(a1));
        Assert.False(mapB.TryGet(a1, out _));
        Assert.False(mapB.Remove(a1));
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => _ = mapB.GetRef(a1));
        Assert.Contains("Cross-map", ex.Message, StringComparison.Ordinal);

        // Bounded exhaustion
        Assert.True(mapA.TryInsert(333, out _));
        Assert.False(mapA.TryInsert(444, out SlotKey failed));
        Assert.True(failed.IsNull);
        Assert.Throws<InvalidOperationException>(() => mapA.Insert(555));
    }

    [Fact]
    public void SteadyStateInsertLookupEnumerateRemove_IsZeroManagedAlloc()
    {
        var map = new SlotMap<long>(initialCapacity: 16, allowGrowth: false);
        AllocAssert.PerOperation(
            () =>
            {
                SlotKey k1 = map.Insert(10L);
                SlotKey k2 = map.Insert(20L);
                long sum = 0;
                foreach (KeyValuePair<SlotKey, long> kv in map)
                {
                    sum += kv.Value;
                }

                if (sum != 30L)
                {
                    throw new InvalidOperationException("Unexpected sum");
                }

                _ = map.Remove(k1);
                _ = map.Remove(k2);
            },
            iterations: 1000,
            maxBytesPerOp: 0.0,
            warmupIterations: 8);
    }

    [Fact]
    public void ThreadConfined_CaptureAcrossTaskRun_ReportsFE0500()
    {
        const string code = """
            using System.Threading.Tasks;
            using Ferrous.Guard;

            public static class Demo
            {
                public static Task Bad()
                {
                    var map = new SlotMap<int>(8);
                    return Task.Run(() => map.Insert(1)); // FE0500
                }
            }
            """;

        CompileAssert.Fails(code, FerrousDiagnostics.ThreadConfinedCapture);
    }

    [Fact]
    public void CrossTypeSlotMaps_HaveDistinctMapIds_AndRejectForeignKeys()
    {
        var intMap = new SlotMap<int>(initialCapacity: 4);
        var strMap = new SlotMap<string>(initialCapacity: 4);

        Assert.NotEqual(intMap.MapId, strMap.MapId);

        SlotKey intKey = intMap.Insert(42);
        SlotKey strKey = strMap.Insert("secret");

        Assert.NotEqual(intKey, strKey);
        Assert.False(strMap.ContainsKey(intKey));
        Assert.False(strMap.TryGet(intKey, out _));
        Assert.False(strMap.Remove(intKey));
        Assert.Throws<InvalidOperationException>(() => _ = strMap.GetRef(intKey));
        Assert.Equal("secret", strMap.GetReadOnlyRef(strKey));
    }

    [Fact]
    public void Enumerator_DetectsMutation_HandlesDefaultAndRepeatedMoveNext()
    {
        SlotMap<int>.Enumerator defaultEnum = default;
        Assert.False(defaultEnum.MoveNext());

        var map = new SlotMap<int>(initialCapacity: 4);
        _ = map.Insert(1);
        _ = map.Insert(2);

        // Exhaust enumerator and ensure repeated MoveNext stays false
        SlotMap<int>.Enumerator e = map.GetEnumerator();
        Assert.True(e.MoveNext());
        Assert.True(e.MoveNext());
        Assert.False(e.MoveNext());
        Assert.False(e.MoveNext());

        // Mutating during enumeration must fail fast instead of looping infinitely
        SlotMap<int>.Enumerator liveEnum = map.GetEnumerator();
        Assert.True(liveEnum.MoveNext());
        _ = map.Insert(99);
        Assert.Throws<InvalidOperationException>(() => _ = liveEnum.MoveNext());
    }
}
