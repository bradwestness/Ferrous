using System.Buffers;
using System.Runtime.InteropServices;
using Faultline.Testing;
using Ferrous.Guard;
using Xunit;

namespace Ferrous.Simulation.Tests;

public sealed class NativeSlabMemorySimTests
{
    [Fact]
    public void NativeSlabPool_MemoryOwnerAndPinQuarantine_ConcurrentFuzz_Explore()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(30),
            async sim =>
            {
                var pool = new NativeSlabPool(blockSize: 64, blockCount: 3, alignment: 64);
                var workers = new Task[6];

                for (int w = 0; w < workers.Length; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int r = 0; r < 6; r++)
                        {
                            bool useMemoryOwner = (workerId + r) % 2 == 0;
                            byte marker = (byte)(((workerId + 1) * 29) + r);

                            if (useMemoryOwner)
                            {
                                IMemoryOwner<byte>? owner = null;
                                while (owner is null)
                                {
                                    try
                                    {
                                        if (!pool.TryRentMemory(out owner, clearBlock: true))
                                        {
                                            await sim.DelayAsync(TimeSpan.FromMilliseconds(1));
                                        }
                                    }
                                    catch (ObjectDisposedException)
                                    {
                                        return;
                                    }
                                }

                                Memory<byte> mem = owner.Memory;
                                mem.Span.Fill(marker);
                                MemoryHandle h1 = mem.Pin();
#pragma warning disable FE0205 // Intentionally testing runtime pin-token defense against copied MemoryHandle
                                MemoryHandle h1Copy = h1;
#pragma warning restore FE0205
                                MemoryHandle h2 = mem.Slice(32, 32).Pin();
                                bool ownerDisposed = false;

                                try
                                {
                                    // Sabotage: direct MemoryManager.Unpin() must be a safe no-op
                                    if (MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(mem, out MemoryManager<byte>? mgr))
                                    {
                                        mgr.Unpin();
                                    }

                                    // Half the time, dispose owner BEFORE unpinning to stress quarantine
                                    if (sim.Random.NextInt(0, 2) == 0)
                                    {
                                        owner.Dispose();
                                        ownerDisposed = true;
                                    }

                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)));

                                    AssertNativeBytes(h1, 32, marker);
                                    h1.Dispose();
                                    h1Copy.Dispose(); // stale copy must NOT steal h2's pin!
                                    AssertNativeBytes(h2, 32, marker);
                                }
                                finally
                                {
                                    h1.Dispose();
                                    h2.Dispose();
                                    if (!ownerDisposed)
                                    {
                                        owner.Dispose();
                                    }
                                }
                            }
                            else
                            {
                                SlabLease lease = default;
                                bool rented = false;
                                while (!rented)
                                {
                                    try
                                    {
                                        rented = pool.TryRent(out lease, clearBlock: true);
                                    }
                                    catch (ObjectDisposedException)
                                    {
                                        return;
                                    }

                                    if (!rented)
                                    {
                                        await sim.DelayAsync(TimeSpan.FromMilliseconds(1));
                                    }
                                }

                                lease.Span.Fill(marker);
                                MemoryHandle pin = lease.Memory.Pin();
                                bool leaseDisposed = false;

                                try
                                {
                                    if (sim.Random.NextInt(0, 2) == 0)
                                    {
                                        lease.Dispose();
                                        leaseDisposed = true;
                                    }

                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)));
                                    AssertNativeBytes(pin, 64, marker);
                                }
                                finally
                                {
                                    pin.Dispose();
                                    if (!leaseDisposed)
                                    {
                                        lease.Dispose();
                                    }
                                }
                            }
                        }
                    });
                }

                // Race pool.Dispose() while workers hold active owners, leases, and quarantined pins
                Task disposer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(4, 15)));
                    pool.Dispose();
                });

                await Task.WhenAll([.. workers, disposer]);
                Assert.True(pool.IsDisposed);
                Assert.Equal(0, pool.ActiveLeases);
                Assert.Equal(0, pool.ActivePins);
                Assert.Equal(0, pool.AvailableBlocks);
            });
    }

    [Fact]
    public void NativeSlabPool_DisposeWhileQuarantinedPinned_ExploreSchedules()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                var pool = new NativeSlabPool(blockSize: 64, blockCount: 1);
                IMemoryOwner<byte> owner = pool.RentMemory(clearBlock: true);
                owner.Memory.Span.Fill(0x6D);
                MemoryHandle pin = owner.Memory.Pin();
                int unpinned = 0;

                Task ownerDisposer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    owner.Dispose();
                });

                Task poolDisposer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    pool.Dispose();
                });

                Task lateRenter = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    try
                    {
                        if (pool.TryRentMemory(out IMemoryOwner<byte>? second))
                        {
                            try
                            {
                                // Slot 0 MUST NOT be rented while pin is still active!
                                Assert.Equal(1, Volatile.Read(ref unpinned));
                            }
                            finally
                            {
                                second.Dispose();
                            }
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        // Expected once poolDisposer wins
                    }
                });

                await sim.YieldAsync();

                // Even if both ownerDisposer and poolDisposer ran, pinned native memory MUST remain intact
                AssertNativeBytes(pin, 64, 0x6D);

                Volatile.Write(ref unpinned, 1);
                pin.Dispose();
                await Task.WhenAll(ownerDisposer, poolDisposer, lateRenter);

                Assert.True(pool.IsDisposed);
                Assert.Equal(0, pool.ActiveLeases);
                Assert.Equal(0, pool.ActivePins);
                Assert.Equal(0, pool.AvailableBlocks);
            },
            new SimScheduleExplorationOptions
            {
                Strategy = SimScheduleExplorationStrategy.Hybrid,
                PctBugDepth = 3,
                MaxPreemptions = 2,
                MaxSchedules = SimConfig.Seeds(64),
            });

        Assert.True(result.SchedulesExplored > 1);
    }

    [Fact]
    public void NativeSlabPool_MemoryInterop_BitForBitDeterministicReplay()
    {
        SimRunner.AssertDeterministic(
            seed: 424242,
            async sim =>
            {
                using var pool = new NativeSlabPool(blockSize: 32, blockCount: 2);
                using MemoryPool<byte> memoryPool = pool.AsMemoryPool(ownsPool: false);
                var trace = new List<string>();
                var traceGate = new Lock();
                var workers = new Task[4];

                for (int w = 0; w < workers.Length; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            IMemoryOwner<byte>? owner = null;
                            while (owner is null)
                            {
                                try
                                {
                                    owner = memoryPool.Rent(16);
                                }
                                catch (InvalidOperationException)
                                {
                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(1));
                                }
                            }

                            MemoryHandle pin = owner.Memory.Pin();
                            try
                            {
                                owner.Memory.Span[0] = (byte)workerId;
                                owner.Dispose(); // quarantine while pinned
                                lock (traceGate)
                                {
                                    trace.Add($"w{workerId}:r{i}:pins={pool.ActivePins}:avail={pool.AvailableBlocks}");
                                }

                                await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)));
                                AssertNativeBytes(pin, 1, (byte)workerId);
                            }
                            finally
                            {
                                pin.Dispose();
                            }
                        }
                    });
                }

                await Task.WhenAll(workers);
                Assert.Equal(32, memoryPool.MaxBufferSize);
                return string.Join("|", trace);
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeSlabPool_MemoryPoolAdapter_ConcurrentRentAndDispose_ExploreSchedules(bool ownsPool)
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                using var pool = new NativeSlabPool(blockSize: 64, blockCount: 2);
                MemoryPool<byte> adapter = pool.AsMemoryPool(ownsPool);
                int adapterDisposed = 0;

                Task disposer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    adapter.Dispose();
                    Volatile.Write(ref adapterDisposed, 1);
                });

                Task renter = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    try
                    {
                        using IMemoryOwner<byte> owner = adapter.Rent(32);
                        owner.Memory.Span.Fill(0x44);
                        using MemoryHandle pin = owner.Memory.Pin();
                        await sim.YieldAsync();
                        AssertNativeBytes(pin, 64, 0x44);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Expected once adapter.Dispose() wins
                    }
                });

                await Task.WhenAll(disposer, renter);
                Assert.Equal(1, Volatile.Read(ref adapterDisposed));
                Assert.Equal(ownsPool, pool.IsDisposed);
                Assert.Equal(0, pool.ActiveLeases);
                Assert.Equal(0, pool.ActivePins);
            },
            new SimScheduleExplorationOptions
            {
                Strategy = SimScheduleExplorationStrategy.Hybrid,
                PctBugDepth = 3,
                MaxPreemptions = 2,
                MaxSchedules = SimConfig.Seeds(64),
            });

        Assert.True(result.SchedulesExplored > 1);
    }

    private static void AssertNativeBytes(in MemoryHandle handle, int count, byte expected)
    {
        // SAFETY: Caller holds an active MemoryHandle pin keeping the native slab block quarantined and live.
        unsafe
        {
            byte* ptr = (byte*)handle.Pointer;
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(expected, ptr[i]);
            }
        }
    }
}
