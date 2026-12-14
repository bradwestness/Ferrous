# Deterministic Simulation Testing with Faultline

**Ferrous** and **[Faultline](https://faultline.westness.cc/)** are sister .NET 10 / .NET 11 libraries built around complementary halves of Rust's reliability story:

- **Ferrous** brings Rust's *compile-time* guarantees (`Result<T, E>`, data-owning `Mutex<T>` / `AsyncMutex<T>` / `AsyncRwLock<T>`, structured concurrency `TaskScope`, `ScopeGuard`, and `FE*` Roslyn analyzers).
- **[Faultline](https://github.com/bradwestness/Faultline)** brings Rust's *MadSim / FoundationDB* **deterministic simulation testing (DST)**—running unmodified `async`/`await` code inside a single-threaded, seed-driven discrete-event simulator with virtual time, per-host clock drift, simulated networks (`SimNetwork`), IL rewriting (`Faultline.Rewriter`), and non-determinism analyzers (`FL0001`–`FL0007`).

The two repositories dogfood each other symmetrically with **zero runtime dependency leaked to consumers**:

- `Faultline` builds all of its `src/` libraries with `Ferrous.Analyzers` (`PrivateAssets="all"`).
- `Ferrous` builds all of its `src/` libraries with `Faultline.Analyzers` (`PrivateAssets="all"`) and stress-tests its runtime primitives in a dedicated test-only project, [`tests/Ferrous.Simulation.Tests`](https://github.com/bradwestness/Ferrous/tree/main/tests/Ferrous.Simulation.Tests), targeting both `net10.0` and `net11.0` (`runtime-async=on`).

---

## Real Bugs & Subtleties Faultline Caught Immediately

Unit tests and multi-threaded stress tests already gave `Ferrous.Concurrency`, `Ferrous.Results`, and `Ferrous.Http` >90% line coverage. Wiring up multi-seed Faultline scenarios (`SimRunner.Explore`) and bit-for-bit replay assertions (`SimRunner.AssertDeterministic`) still exposed **seven concrete bugs and runtime subtleties** on the very first run:

### 1. `AsyncMutex<T>`: Dispose-While-Held Crash & Dispose-While-Waiting Hang
Under Faultline's single-threaded scheduler, disposing `AsyncMutex<T>` while tasks were holding or awaiting the lock failed on **Seed 1**:

- **Crash on guard teardown:** Disposing `AsyncMutex<T>` while an `AsyncMutexGuard<T>` was active caused `guard.Dispose()` to call `_semaphore.Release()` on an already-disposed `SemaphoreSlim`, throwing `ObjectDisposedException` inside `using` cleanup.
- **Permanent waiter hang:** Calling `SemaphoreSlim.Dispose()` while callers were awaiting `WaitAsync` does not fault pending async waiters—leaving them hung forever (caught instantaneously as a `SimDeadlockException` in Faultline).

**Fix:** Replaced `SemaphoreSlim` inside [`AsyncMutex<T>`](https://github.com/bradwestness/Ferrous/blob/main/src/Ferrous.Concurrency/AsyncMutex.cs) with a lock-guarded FIFO `IValueTaskSource<AsyncMutexGuard<T>>` waiter queue. Uncontended acquisitions remain zero-allocation, `Dispose()` deterministically faults all queued waiters with `ObjectDisposedException`, and active guards always dispose cleanly without throwing.

### 2. `.NET 11` `runtime-async=on` Continuation Dispatch Subtlety
After fixing `AsyncMutex<T>` and `AsyncRwLock<T>`, **16/16 simulation tests passed on `.NET 10`**, while **6 tests still deadlocked on `.NET 11` (`runtime-async=on`)**.

Isolating the difference revealed a `.NET 11` runtime-async nuance: awaiting a `Task`-backed `ValueTask<T>` whose underlying `TaskCompletionSource` specifies `TaskCreationOptions.RunContinuationsAsynchronously` can briefly bounce a continuation onto the real CLR `ThreadPool` before posting back to `SynchronizationContext.Current`. In a single-threaded simulator, that ThreadPool hop races with the simulation loop and triggers `SimDeadlockException`.

**Fix:** Migrated [`AsyncMutex<T>`](https://github.com/bradwestness/Ferrous/blob/main/src/Ferrous.Concurrency/AsyncMutex.cs), [`AsyncRwLock<T>`](https://github.com/bradwestness/Ferrous/blob/main/src/Ferrous.Concurrency/AsyncRwLock.cs), and concurrent [`TaskScope.DisposeAsync()`](https://github.com/bradwestness/Ferrous/blob/main/src/Ferrous.Concurrency/TaskScope.cs) waiters to `IValueTaskSource` / `IValueTaskSource<T>` (`ManualResetValueTaskSourceCore<T>` with `RunContinuationsAsynchronously = true`):

- Posts continuations synchronously to `SimSynchronizationContext` on **both `.NET 10` and `.NET 11` (`runtime-async=on`)**.
- Preserves asynchronous continuation safety in production (never hijacking the lock releaser's stack).
- Cuts contended waiter heap allocations from **3 objects** (`Waiter` + `TaskCompletionSource<T>` + `Task<T>`) down to **1**.

### 3. `TaskScope`: Concurrent `DisposeAsync()`, Exception Masking & Cancellation Classification
Adversarial `TaskScope` simulations caught three structured-concurrency edge cases:

- **Concurrent `DisposeAsync()` drain race:** An early `Interlocked.Exchange` guard let a second concurrent `DisposeAsync()` caller return immediately *before* child tasks finished draining—breaking structured concurrency's core invariant (`activeChildren == 0` on return). Fixed by tracking concurrent disposers with `IValueTaskSource` waiters until the drain completes.
- **`RunAsync` exception masking:** If a child task faulted and the `RunAsync` body *also* threw its own exception, `await using` called `DisposeAsync()`, which rethrew `_firstFailure` and silently swallowed the body's exception. Fixed so `RunAsync` still cancels and drains all children while preserving the body's exception.
- **Unrelated child `OperationCanceledException`:** `RunTrackedAsync` previously matched `when (token.IsCancellationRequested)` without checking `oce.CancellationToken`, allowing an unrelated per-request timeout `OperationCanceledException` racing with sibling cancellation to be swallowed as cooperative scope cancellation. Fixed to verify `oce.CancellationToken == scopeToken || oce.CancellationToken == CancellationToken.None`.

### 4. `AsyncRwLock<T>`: Guard Copy Double-Dispose Underflow Protection
Because `AsyncReadGuard<T>` and `AsyncWriteGuard<T>` are value-type structs (so they can cross `await`), accidentally copying and double-disposing a guard previously decremented `_state` below zero (`-1`, mimicking an active writer forever). Added state underflow guards in `ReleaseRead()` / `ReleaseWrite()` alongside `AsyncMutex.Release()`.

### 5. `TypedChannel.ReceiveAllAsync`: Preserving `SynchronizationContext`
Delegating directly to `ChannelReader<T>.ReadAllAsync(...)` inherited the BCL iterator's internal `.ConfigureAwait(false)`, allowing continuations to escape `SimSynchronizationContext`. Implementing `ReceiveAllAsync` directly with `while (await _reader.WaitToReadAsync(cancellationToken))` keeps streaming deterministic without altering production throughput when `SynchronizationContext.Current` is `null`.

### 6. `Instant.Now()`: Transparent Virtualization & Clock Drift Compatibility
`Instant.Now()` previously called `Stopwatch.GetTimestamp()` and `Stopwatch.GetElapsedTime(...)` directly with a `null` `TimeProvider`, which prevented comparing `Instant.Now()` with `Instant.Now(TimeProvider.System)` and diverged when `Faultline.Rewriter` intercepted `Stopwatch.GetTimestamp()`.

Delegating `Instant.Now()` to `Instant.Now(TimeProvider.System)` keeps zero-allocation performance, makes `Instant.Now()` comparable with `Instant.Now(TimeProvider.System)`, and lets `Faultline.Rewriter` automatically virtualize `Instant.Now()`—including per-host `SimClock` offsets and linear ppm drift!

### 7. `Ferrous.Http`: Mid-Body Network Faults, Invalid Charsets & Cancellation Sweeps
Running `Ferrous.Http` against `SimNetwork` partitions, host crashes (TCP RST), `SimChaosProfiles.RollingRestarts`, `SimRunner.SweepCancellation`, and mid-body stream faults led to consolidating request/response handling into a single `SendAndReadAsync<T>` helper:

- Guarantees `using HttpResponseMessage response` on both 2xx and non-2xx paths (preventing response leaks if reading a non-2xx error body fails).
- Catches `HttpRequestException`, `IOException`, timeout `OperationCanceledException` (when `!cancellationToken.IsCancellationRequested`), `JsonException`, and invalid `Content-Type` charset errors (`InvalidOperationException` / `NotSupportedException`) across response reads so network/content faults always return typed `Result.Err(HttpError)` while caller cancellation propagates cleanly.

### 8. Faultline `1.6.1` Adversarial Sweep Findings (`ExploreSchedules`, `SweepCancellation`, Liveness & Blanket Preemption Injection)
Upgrading to **Faultline `1.6.1`** and adding `AdversarialFaultlineTests` (whole-assembly synchronous preemption-point injection with lock-critical-section safety, bounded-preemption `SimRunner.ExploreSchedules`, strict per-await `SimRunner.SweepCancellation` / `SweepException`, and `SimWorld.AssertProgressAsync`) exposed five more edge-case bugs:

- **Stale copied guard structs releasing active locks (`AsyncMutex<T>`, `AsyncRwLock<T>`, `Mutex<T>`, `RwLock<T>`):** Disposing a copied value-type guard after the lock moved on to another holder (or within the same concurrent read batch) could release another holder's lock or corrupt the active reader count. Fixed with monotonic acquisition tokens on all 6 async & sync guards plus a new compile-time Roslyn analyzer rule **`FE0205`** (`GuardStructCopyAnalyzer`) forbidding by-value copies of `[MustUse]` disposable guard structs.
- **Unbounded canceled-waiter retention (`AsyncMutex<T>`, `AsyncRwLock<T>`):** Replaced `Queue<Waiter>` with an intrusive doubly-linked FIFO queue so canceled waiters unlink in O(1) immediately while a lock is held.
- **`TaskScope.RunAsync` parent cancellation swallowing:** `SimRunner.SweepCancellation` caught `TaskScope.RunAsync(..., ct)` silently returning normally when `ct` fired during `WaitAllAsync()` and leaking the disposed linked token when `ct` fired during `body`. Fixed to propagate `ct` cleanly after draining all children.
- **`TaskScope.DisposeAsync()` post-`WaitAllAsync` hang:** `SimWorld.AssertProgressAsync` caught `DisposeAsync()` skipping `Cancel()` and hanging if a new child was spawned after an earlier `WaitAllAsync()` call. Fixed by resetting `_awaited` under `_gate` on every `Spawn`.
- **`TypedChannel.ReceiveAllAsync` mid-buffer cancellation:** Fixed `ReceiveAllAsync(ct)` to check `ct.ThrowIfCancellationRequested()` before each buffered `TryRead` so canceled consumers stop immediately without stealing items from sibling consumers.

### 9. `PooledValueTaskSource`, `NativeSlabPool` & `NativeArena` Preemption & Schedule Exploration
Enabling blanket Faultline `1.6.1` preemption injection on `Ferrous.Guard` alongside `Ferrous.Concurrency` (`PooledValueTaskSourceAndAllocatorsSimTests`) verified:

- **`PooledValueTaskSource` / `PooledValueTaskSource<T>`:** Zero ABA corruption, zero lost wakeups, and zero pool leaks under concurrent producer/consumer storms (`SimRunner.Explore`), bounded-preemption races (`ExploreSchedules`, `MaxPreemptions = 2`), per-await `SweepCancellation` / `SweepException`, and 50× fuzzing across both `net10.0` and `net11.0` (`runtime-async=on`).
- **`NativeSlabPool` & `NativeArena`:** Zero cross-worker byte corruption, stale-copy disposal safety, and deferred native free when `pool.Dispose()` races active `SlabLease` holders under `ExploreSchedules` (which also caught `ObjectDisposedException.ThrowIf` passing `nameof(SlabLease)` instead of `typeof(SlabLease)`).

### 10. Caches, `SlotMap`, `SpscRingBuffer`, `WatchChannel` & 50× Fuzz Discovery (`Seed=365`)
Adding dedicated Faultline `1.6.1` suites (`CachesSimTests`, `SlotMapSimTests`, `SpscRingBufferSimTests`, `WatchChannelSimTests`, `NativeSlabCacheSimTests`) and running **50× fuzzing** (1,500+ seeds, 3,200 schedules across both `net10.0` and `net11.0` `runtime-async=on`) verified tear-free seqlock reads, wait-free SPSC wraparound FIFO ordering, `WatchChannel` cancel-vs-send races, and uncovered one subtle ABA edge case:

- **`NativeSlabCache<TKey>` pin-bit reuse ABA (`Seed=365`):** Under 50× fuzzing, when a resident slot stayed resident after `PinCount` drained to 0 (or while sibling readers overlapped), reusing pin bit 0 within the same generation allowed a stale copy of an earlier `SlabCachePin` to unpin a newer reader. Fixed with monotonic per-epoch `IssuedPinMask`, generation bump whenever `PinCount` drains to 0, and per-token `OverflowTokens` past 64 continuous overlapping pins—passing all 1,500 seeds cleanly.
- **`NativeSlabPool` zero-pinning `Memory<byte>` / `IMemoryOwner<byte>` / `MemoryPool<byte>` (`NativeSlabMemorySimTests`):** Verified pin quarantine (disposing an owner/lease while pinned), deferred `NativeMemory.AlignedFree` when `pool.Dispose()` races quarantined pins, `AsMemoryPool()` concurrent rent-vs-dispose schedule exploration, and adversarial review hardening with per-pin pooled `NativeSlabPinToken` instances so copied `MemoryHandle` double-disposals or direct `MemoryManager<byte>.Unpin()` calls cannot steal another active pin's refcount.

### 11. Pooled Contended Locks, `Ferrous.AspNetCore` Over `Faultline.AspNetCore` & Async Railway Combinators
- **Zero-alloc pooled lock waiters (`AsyncMutexSimTests`, `AsyncRwLockSimTests`):** Added bounded-preemption `ExploreSchedules` recycling stress tests and `AsyncRwLock` per-await `SweepCancellation` tests covering pooled `IValueTaskSource<T>` waiter recycling across concurrent grants, cancels, and disposes (50× fuzzing across `net10.0` and `net11.0`).
- **`Ferrous.AspNetCore` over `Faultline.AspNetCore` virtual transport (`AspNetCoreKestrelSimTests`):** Exercises `FerrousResultEndpointFilter` (`Option.Some` → `200 OK`, `Option.None` → `404 Not Found`, `Result.Err` → `422` RFC 7807 `ProblemDetails`) end-to-end over `AddFaultlineTransport` (`SimConnectionListenerFactory` / `SimConnectionContext` `IDuplexPipe`) and `Ferrous.Http` (`SimHttpMessageHandler`) under network partitions/heals, per-await `SweepCancellation`, and bit-for-bit deterministic replay.
- **Async railway combinators (`AsyncRailwaySimTests`):** Exercises `BindAsync`, `EnsureAsync`, `TapAsync`, `MapAsync`, `MapErrAsync`, LINQ `SelectMany`, and `Option<T>` async chains under multi-seed cancellation storms, `SweepCancellation`, `SweepException`, and `AssertDeterministic`, verifying exact short-circuiting and zero leaked `AsyncMutexGuard<T>` / `ScopeGuard` resources.

### 12. Faultline `2.0.0` (DPOR + PCT) & `ArenaSpan<T>` DST Coverage
- **DPOR + Probabilistic Concurrency Testing (`Hybrid` & `Pct` depth 4):** Upgraded to **Faultline `2.0.0`** and switched every `ExploreSchedules` suite across `AsyncMutex<T>`, `AsyncRwLock<T>`, `PooledValueTaskSource`, `NativeSlabPool`, `NativeSlabCache`, `NativeSlabMemory`, `ConcurrentClockCache`, `SpscRingBuffer`, `WatchChannel`, and `AdversarialFaultlineTests` to `SimScheduleExplorationStrategy.Hybrid` (`PctBugDepth = 3`), plus dedicated 4-actor `SimScheduleExplorationStrategy.Pct` (`PctBugDepth = 4`) waiter-recycling & dispose-ABA tests on `AsyncMutex<T>` and `AsyncRwLock<T>`.
- **PCT spin-loop starvation discovery (`SpscRingBufferSimTests`):** Under strict PCT priority scheduling, unbacked `while (...) { await sim.YieldAsync(); }` spin-loops in the test harness starved the lower-priority peer when the 4-slot ring filled or drained (`Schedule=s5:pct3@83`); backing off 1 virtual tick (`sim.DelayAsync(TimeSpan.FromTicks(1))`) when full/empty restored liveness while keeping simultaneous write/read yields preemptible.
- **`ArenaSpan<T>` DST coverage (`PooledValueTaskSourceAndAllocatorsSimTests`):** Covers `AllocateSpan<T>`, `TryAllocateSpan<T>`, `.Slice(...)`, `.ElementAt(...)`, cross-arena handle isolation, and `Hybrid` PCT `Reset()` / `Dispose()` races under `AsyncMutex<NativeArena>`. All 84 simulation tests pass at **50×** fuzz scale in ~6 s across both `net10.0` and `net11.0` (`runtime-async=on`).

---

## Running & Replaying the Simulation Suite

```bash
# Run the fast CI simulation suite (~80 ms) across net10.0 and net11.0
dotnet test tests/Ferrous.Simulation.Tests/Ferrous.Simulation.Tests.csproj -c Release

# Run a deeper on-demand fuzz pass (10× seed budget) when touching concurrency/async/time/HTTP primitives
FAULTLINE_SEED_MULTIPLIER=10 dotnet test tests/Ferrous.Simulation.Tests/Ferrous.Simulation.Tests.csproj -c Release

# Replay a specific seed with full Faultline tracing enabled
FAULTLINE_SEED=4242 dotnet test tests/Ferrous.Simulation.Tests/Ferrous.Simulation.Tests.csproj -c Release

# Or fuzz across hundreds of seeds using the Faultline CLI tool
dotnet tool install -g Faultline.Tool
dotnet fl fuzz tests/Ferrous.Simulation.Tests/Ferrous.Simulation.Tests.csproj --seeds 200
```

Want deterministic simulation testing for your own .NET services? Check out **[Faultline](https://faultline.westness.cc/)** (`dotnet add package Faultline` / `Faultline.Testing` / `Faultline.Rewriter` / `Faultline.Analyzers`).
