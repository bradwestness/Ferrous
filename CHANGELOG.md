# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [3.9.0] - 2026-12-13

### Added
- **Faultline `2.0.0` (DPOR + PCT) Upgrade & `ArenaSpan<T>` DST Coverage (`tests/Ferrous.Simulation.Tests`):**
  - Upgraded `Faultline`, `Faultline.Analyzers`, `Faultline.AspNetCore`, `Faultline.Rewriter`, and `Faultline.Testing` to **`2.0.0`** in `Directory.Packages.props`.
  - Upgraded all schedule-exploration suites (`AsyncMutex`, `AsyncRwLock`, `PooledValueTaskSource`, `NativeSlabPool`, `NativeSlabCache`, `NativeSlabMemory`, `ConcurrentClockCache`, `SpscRingBuffer`, `WatchChannel`, and `AdversarialFaultlineTests`) to Faultline `2.0.0` `SimScheduleExplorationStrategy.Hybrid` (DPOR-pruned bounded preemption + PCT depth 3), and added dedicated 4-actor `Pct` depth-4 pooled-waiter recycling & dispose-ABA tests for `AsyncMutex<T>` and `AsyncRwLock<T>`.
  - Extended `PooledValueTaskSourceAndAllocatorsSimTests` to cover `ArenaSpan<T>` (`.Slice(...)`, `.ElementAt(...)`, cross-arena isolation, and `Hybrid` PCT reset/dispose races under `AsyncMutex<NativeArena>`).
- **Expanded Faultline Deterministic Simulation Suite (`tests/Ferrous.Simulation.Tests`):**
  - Added `AspNetCoreKestrelSimTests` exercising `Ferrous.AspNetCore` (`FerrousResultEndpointFilter`, `Result`/`Option` → HTTP/RFC 7807 `ProblemDetails`) end-to-end over `Faultline.AspNetCore` virtual Kestrel transport (`AddFaultlineTransport`, `SimConnectionListenerFactory`, `SimConnectionContext` `IDuplexPipe`) and `Ferrous.Http` (`SimHttpMessageHandler`) under network partitions/heals, per-await `SweepCancellation`, and bit-for-bit deterministic replay (`AssertDeterministic`).
  - Added `AsyncRailwaySimTests` verifying `BindAsync`, `EnsureAsync`, `TapAsync`, `MapAsync`, `MapErrAsync`, LINQ `SelectMany`, and `Option<T>` async chains under multi-seed cancellation storms, `SweepCancellation`, `SweepException`, and deterministic replay across `.NET 10` and `.NET 11` (`runtime-async=on`).
- **`Ferrous.Guard` (`ArenaSpan<T>` Typed Off-Heap Slices):**
  - Added generational `ArenaSpan<T>` (`where T : unmanaged`) with O(1) `.Slice(...)` and `.ElementAt(...) -> ArenaRef<T>`, plus `AllocateSpan<T>`, `TryAllocateSpan<T>`, `GetSpan<T>`, `GetReadOnlySpan<T>`, and `IsValid<T>` on `NativeArena` (including `ReadOnlySpan<T>` copy overloads, overflow-checked byte sizing, and `LayoutKind.Auto` alignment support).
  - Decomposed `NativeArena` into `NativeArena.cs`, `NativeBumpBlock.cs`, `NativeLayout.cs`, and `ArenaSpan.cs`, dropping `NativeArena.cs` below the 500-line ceiling and removing it from `scripts/file-size-baseline.txt`.
- **`Ferrous.Ownership` (`FE0205` Mutable BCL Guard Structs & Modern C# Copy Hardening):**
  - Extended `FE0205` (`GuardStructCopyAnalyzer`) to flag by-value copies of mutable BCL guard structs (`System.Buffers.MemoryHandle`, `System.Threading.Lock.Scope`, `System.Threading.AsyncFlowControl`) while excluding idempotent/no-op structs (`CancellationTokenRegistration`, collection enumerators).
  - Hardened `FE0205` across modern C# operations (`?:`, `??`, `??=`, `switch` expressions, `?.`, deconstruction assignments, positional/list/property subpatterns, `this`/`base` inside structs/ref structs, ref-returning methods, `[^1]` implicit indexers, `[InlineArray]` access, and `using`-managed guards returned or passed to `out`), decomposed cleanly into `GuardStructCopyAnalyzer`, `GuardStructClassifier`, `GuardOperationInspector`, and `GuardPatternInspector`.
- **`Ferrous.Concurrency` (Zero-Alloc Contended Async Locks):**
  - Backed `AsyncMutex<T>` and `AsyncRwLock<T>` contended waiter queues with bounded per-lock pooled `IValueTaskSource<T>` recycling (`PooledWaiterState<TResult>`, `WaiterQueue<TNode>`, `WaiterPool<TNode>`) and intrusive wake lists—achieving **0.0 bytes/op** steady-state contended lock handoffs (verified via `AllocAssert.PerOperationAsync`) without shared static state across worlds/tests.
  - Hardened contended handoffs against cancellation-callback ABA races, concurrent pending double-awaits, inline re-entrant `OnCompleted`, and throwing `SynchronizationContext.Post` / `TaskScheduler.QueueTask` callbacks (isolating failures per waiter and reclaiming orphaned lock permits so guard disposal never throws or deadlocks). Decomposed `AsyncRwLock.cs` below the 500-line ceiling and removed it from `scripts/file-size-baseline.txt`.
- **Zero-Config GitHub Action & Code Scanning Integration (`action.yml`):**
  - Added a reusable composite GitHub Action (`uses: bradwestness/Ferrous@main`) wrapping `dotnet fe check --format json --sarif` with full support for `pedantic`, `warn-only`, `baseline`, `rules`, `configuration`, `no-restore`, `no-relax-tests`, and `embed-attributes`.
  - Automatically renders a Markdown triage table to `$GITHUB_STEP_SUMMARY`, uploads merged SARIF 2.1.0 to GitHub Code Scanning (`github/codeql-action/upload-sarif@v4`) before enforcing exit status so PR annotations appear even on failing builds, falls back to escaped workflow annotations when `upload-sarif: 'false'`, and exposes structured step outputs (`passed`, `exit-code`, `sarif-file`, `total`, `errors`, `warnings`, `new-count`, `baselined-count`, `resolved-count`).
- **`Ferrous.Tool` (`dotnet fe check` Triage & Incremental Adoption):**
  - Added `--summary` to print grouped `FE*` diagnostic counts by rule and by project/TargetFramework from merged SARIF 2.1.0 runs.
  - Added `--baseline <sarif>` for incremental CI adoption on legacy multi-project repos—fails only on *new* diagnostics (and build compilation errors) using a 4-pass TFM-scoped multiset matcher that tolerates line-number shifts and cross-machine/cross-directory paths while pinpointing exact newly introduced duplicate lines and reporting resolved baseline counts.
  - Added `--rules <prefix|id,...>` (repeatable, comma-separated, supports `*`/`all` and opt-in rules like `FE0435`) to filter both Roslyn `.globalconfig` severity injection and merged SARIF/summary/baseline output.
  - Added `--format json` (and `--help` / inline `--flag=value` syntax) emitting deterministic machine-readable reports (and structured JSON error payloads) for CI and agentic coding pipelines.

### Changed
- **Zero-Exception 500-Line Source File Ceiling:**
  - Paid down all 15 remaining legacy files in `scripts/file-size-baseline.txt` by decomposing each by responsibility into cohesive collaborating types (no `partial` class splits) across `Ferrous.Guard`, `Ferrous.Concurrency`, `Ferrous.Testing`, `Ferrous.Pedantic`, `Ferrous.States`, `Ferrous.Unions`, `Ferrous.Ownership`, and `Ferrous.Concurrency.Analyzers`, and removed `scripts/file-size-baseline.txt` completely so `./scripts/check-file-sizes.sh` enforces a strict 500-line ceiling on every production `src/**/*.cs` file.

### Fixed
- **`Ferrous.Tool` (`dotnet fe check`):**
  - Passed `--disable-build-servers` to `dotnet build` to prevent persistent `VBCSCompiler`/MSBuild daemons from inheriting redirected stdout/stderr pipes on Linux/macOS.
  - Propagated all 6 AOT/pedantic `<CompilerVisibleProperty>` entries (lighting up `FE0446` in zero-dependency `dotnet fe check`), passed `-p:FerrousRelaxInTests=false` under `--no-relax-tests`, cleared `<WarningsAsErrors>`/`<CodeAnalysisTreatWarningsAsErrors>` globally under `--warn-only`/`--baseline`, disambiguated parallel SARIF filenames via `[MSBuild]::StableStringHash`, and added strict unknown-flag / SARIF 2.1.0 `suppressions`/`kind`/`level`/`ruleIndex` handling.

## [3.8.5] - 2026-12-12

### Fixed
- **`Ferrous.Pedantic` (`FE0434`):** Exempted timerless, unlinked `CancellationTokenSource` fields (`new CancellationTokenSource()` without `CancelAfter(...)` or `WaitHandle` access) while continuing to flag timer-constructed (`new CancellationTokenSource(delay)`), `CancelAfter`-armed, `CreateLinkedTokenSource(...)`-initialized, and `WaitHandle`-accessing fields; also followed explicit interface implementations (`IDisposable.Dispose` / `IAsyncDisposable.DisposeAsync`) and their helper methods when verifying field disposal.

## [3.8.4] - 2026-12-11

### Fixed
- **`Ferrous.Pedantic` (`FE0439`):** Exempted write-only buffer resets (`array.AsSpan().Clear()`, `array.AsSpan().Fill(...)`, `array.AsMemory().Span.Clear()`) on rented `ArrayPool<T>` arrays (eliminating false positives such as `Microsoft.Data.SqlClient`'s `SniNativeWrapper`) while continuing to flag unsliced reads.
- **`Ferrous.Pedantic` (`FE0408`):** Exempted `Interlocked.CompareExchange` and `Interlocked.Exchange` calls returning a previously stored `Task` reference (eliminating false positives in `SqlConnection`, `SqlSequentialStream`, and `SqlSequentialTextReader`).
- **`Ferrous.Tool` (`dotnet fe check`):** Normalized relative `.csproj`/`.sln` target paths via `Path.GetFullPath(...)` before invoking `dotnet build` from the project directory, fixing `MSB1009` on relative paths.

## [3.8.3] - 2026-12-10

### Fixed
- **`Ferrous.Pedantic` (`FE0442`):** Recognized `GCHandle` ownership transfer into `new System.Buffers.MemoryHandle(...)` (eliminating false positives on `MemoryManager<T>.Pin()` implementations such as `StackExchange.Redis`'s `RESPite.Buffers.RefCountedBuffer`) while continuing to catch use-after-free when a previously freed `GCHandle` is passed to `MemoryHandle` and leaks of unwrapped pinned handles. Extracted `UnmanagedMemoryOperations` to drop `UnmanagedMemorySafetyAnalyzer.cs` below the 500-line ceiling.

## [3.8.2] - 2026-12-10

### Added
- **Documentation — Maintainer Hardening Guide:** Added [`docs/Maintainer-Hardening-Guide.md`](docs/Maintainer-Hardening-Guide.md), a zero-touch baseline, tiered triage, and CI ratcheting playbook for OSS .NET maintainers, wired into the Wiki sidebar, home page, and OSS sweep index.

### Fixed
- **`Ferrous.Pedantic` (`FE0419`):** Subtracted locals disposed inside `ControlFlowBranch.FinallyRegions` when evaluating early `return` exits (eliminating false positives on `try { if (...) return ...; } finally { x?.Dispose(); }` such as `NpgsqlConnector.TryNegotiateGssEncryption`), and recognized ownership transfer into local aliases of external property/field-backed collections (`var cols = table.Columns; cols.Add(col);` such as `NpgsqlDataAdapter.Fill`) while still reporting leaks added to locally constructed collections.
- **`Ferrous.Concurrency.Analyzers` (`FE0505`):** Stopped recording cross-instance lock-order edges from `this`'s instance locks into instance locks acquired through a freshly allocated local (`var fresh = new Connector(); fresh.DoCancel();`, such as `NpgsqlConnector.PerformPostgresCancellation`) while preserving same-instance and static-lock deadlock detection.

## [3.8.1] - 2026-12-10

### Fixed
- **`Ferrous.Pedantic` (`FE0419`):** Extended same-compilation interprocedural ownership tracking (`InterproceduralHelper.CalleeDisposesOrStoresParameter`) to recognize helper methods that store a disposable parameter into a field/property or field/property-backed collection (`Add`/`TryAdd`/`AddOrUpdate`/`GetOrAdd`/`Enqueue`/`Push`/indexer), eliminating false positives on tracking helpers such as `Azure.Messaging.ServiceBus`'s `AmqpConnectionScope.StartTrackingLinkAsActive` while preserving leak detection when callees only inspect the resource.

## [3.8.0] - 2026-12-10

### Added
- **`Ferrous.Pedantic` (`FE0419`):** Added `HttpClient` response-leak detection (`SendAsync`, `Send`, `GetAsync`, `PostAsync`, `PutAsync`, `DeleteAsync`, `PatchAsync` returning `HttpResponseMessage`, unwrapped through `await` / `.ConfigureAwait(...)`), live-local overwrite-without-dispose tracking (catching leaked responses/disposables overwritten across retry loops such as `Confluent.SchemaRegistry`'s `RestService.SendRequest`), and CFG flow-capture + branch-null-check resolution so `response?.Dispose()` and `if (response != null) response.Dispose();` produce zero false positives.

### Fixed
- **`Ferrous.Concurrency.Analyzers` (`FE0504`):** Resolved the nearest enclosing callable (`IAnonymousFunctionOperation` / `ILocalFunctionOperation`) for each `IReturnOperation` so `using` + `return` inside an `async` lambda (e.g. `Task.Run(async () => { using var x = ...; return await ...; })`) inside a non-`async` outer method no longer triggers false positives, while still flagging non-`async` lambdas/methods that return unawaited tasks capturing disposed resources.
- **`Ferrous.Ownership` (`FE0202`):** Exempted passing a reference-type variable simultaneously as receiver and `out` parameter (`node.TryGetValue(key, out node)`) when not annotated `[BorrowMut]`, while preserving checks for `ref` parameters and value-type receivers.
- **`Ferrous.Pedantic` (`FE0442`):** Recognized ownership transfer of unmanaged pointers (`Marshal.AllocCoTaskMem` / `AllocHGlobal` / `NativeMemory.Alloc*`) assigned to `out` or `ref` parameters, and recognized `GCHandle.ToIntPtr(gch)` as native-callback handle ownership transfer (eliminating 22/26 false positives on `Confluent.Kafka` while preserving all 3 real pinned-handle leaks in `SafeKafkaHandle.cs`).
- **`Ferrous.Pedantic` (`FE0419`):** Added branch-sensitive `ConcurrentDictionary.TryAdd` ownership tracking on field/property-backed collections so `if (!dict.TryAdd(key, x)) { x.Dispose(); }` no longer false-positives while forgetting `Dispose()` on the `false` branch still reports a leak.
- **`Ferrous.Tool` (`dotnet fe check --warn-only`):** Emitted a temporary `.globalconfig` downgrading error-default Ferrous rules (`InitCommand.ErrorRules`, such as `FE0201`–`FE0203`) to `warning` so `--warn-only` sweeps always complete and emit full SARIF reports.

## [3.7.2] - 2026-12-07

### Fixed
- **`Ferrous.Concurrency.Analyzers` (`FE0501`):** Recognized `Volatile.Read(ref ...)` (`RefKind.In` / `RefKind.RefReadOnlyParameter`) as a synchronized access on non-public static primitives, and fixed `string.Join`/`string.Concat` matching (`SpecialType.System_String`) for read-only non-public `static readonly` arrays.
- **`Ferrous.Testing` (`AllocAssert`):** Primed `ManualResetValueTaskSourceCoreShared.s_sentinel` inside `ValueTaskAllocRunner`'s static constructor so `AllocAssert.ZeroAsync(..., warmupIterations: 0)` with a suspending `ManualResetValueTaskSourceCore<T>` no longer charges the one-time 56-byte BCL sentinel delegate allocation on first use.

## [3.7.1] - 2026-12-05

### Fixed
- **`Ferrous.Pedantic` Precision & False-Positive Hardening:**
  - **`FE0437`:** Unwrapped named/nested `ValueTuple<...>` and `Nullable<T>` hash keys so equatable tuple/nullable keys no longer trigger false positives, while still flagging non-equatable struct elements inside tuples.
  - **`FE0415`:** Recognized explicit `unchecked(...)` expressions and `unchecked { }` blocks (stopping at local functions/lambdas), unsigned bounds-check idioms (`(uint)i < (uint)len`), `BitOperations.*` arguments, and provably in-range integral expressions (`Math.Min`/`Max`/`Clamp`, `%`, `&`, and bounded `+`/`-`) via exact `decimal` interval analysis.
  - **`FE0446`:** Gated reflection-based `JsonSerializer` warnings on explicit AOT/trimming intent (`IsAotCompatible`, `PublishAot`, `IsTrimmable`, `EnableTrimAnalyzer`, `EnableAotAnalyzer`, or `FerrousPedantic`, exposed via `CompilerVisibleProperty`), and checked `method.OriginalDefinition.Parameters` to prevent generic type-argument false negatives.
  - **`FE0428`:** Checked the full containing type accessibility chain (skipping `private` and `file` records/types), exempted `byte[]`/`char[]` blobs by default (opt-in via `dotnet_diagnostic.FE0428.include_byte_arrays = true`), and noted interface enumeration boxing in the help text.
  - **`FE0406`:** Exempted `!` inside `Expression<TDelegate>` lambdas and `IQueryable<T>` query clauses (where `?.` is illegal, `CS8072`), and tailored the help text for `Try*` `out` `null!`/`default!`/`out x!` sentinels to suggest `[MaybeNullWhen(false)]`.
  - **`FE0411`:** Exempted filtered `OperationCanceledException` catches referencing a `CancellationToken`, empty catches falling straight through to an unconditional `throw`, and optional commented catches (`dotnet_diagnostic.FE0411.allow_commented = true`).
  - **`FE0419`:** Skipped in-compilation `IDisposable`/`IAsyncDisposable` types with no disposable fields and exclusively no-op `Dispose`/`DisposeAsync` implementations (including stateless `DbDataReader` stubs without a non-noop `Close()` override or interface DIM).
  - **`FE0400`:** Subtracted enum members eliminated by dominating early-exit `if` guards immediately preceding a `switch` (clearing eliminated members on reassignment/mutation).
  - **`FE0445`:** Tailored help text for `DateTime.UtcNow` / `DateTimeOffset.UtcNow` polling deadlines to recommend `Stopwatch.GetTimestamp()` / `TimeProvider.GetTimestamp()`, and relaxed `FE0445` in test projects (`Ferrous.Pedantic.TestRelaxation.globalconfig`).
- **`Ferrous.Concurrency.Analyzers` Precision & False-Positive Hardening:**
  - **`FE0500`:** Exempted `this` captures of classes that are not explicitly `[ThreadConfined]` (and stopped treating private collection fields as making a type `!Send` when the type declares a synchronization primitive such as `Lock`, `SemaphoreSlim`, `ReaderWriterLockSlim`, `Mutex`, `SpinLock`, or Ferrous locks), exempted read-only captures of BCL collections (`Dictionary`/`List`/`HashSet`) that are neither mutated/escaped in the lambda nor mutated after the thread boundary (including loop-carried and conditional-access mutations), and unwrapped struct member/array writes in `HasUnsynchronizedWrite`.
  - **`FE0501`:** Added compilation-wide usage tracking (`StaticFieldUsageTracker`, normalized on `OriginalDefinition`) so non-public `static` primitives accessed exclusively via `Interlocked.*`/`Volatile.*` (`ref` parameter) and non-public `static readonly` lookup tables/arrays that are never mutated (including via `AsSpan()`/`AsMemory()`, `?.`, or `ref` element aliasing) or escaped no longer trigger false positives.
- **`Ferrous.Testing` (`CompileAssertOptions`):** Added `GlobalAnalyzerConfigOptions` support so in-memory `CompileAssert` tests can supply `.editorconfig` and `build_property.*` options to analyzers.

## [3.7.0] - 2026-12-04

### Added
- **`Ferrous.Guard` (`FixedLruCache<TKey, TValue>`, `SlotMap<T>`, `SlotKey`, `NativeSlabCache<TKey>`, `SlabCachePin`):**
  - Added `[ThreadConfined]` `FixedLruCache<TKey, TValue>` (flat-array exact O(1) LRU cache with 0 steady-state allocations and by-value eviction return).
  - Added `[ThreadConfined]` `SlotMap<T>` + generational `SlotKey` (`MapId`, `Index`, `Generation`) inspired by Rust's `slotmap` (O(1) insert/lookup/ref/remove, ABA-proof cross-map & stale-key rejection, zero-alloc `struct` enumerator).
  - Added thread-safe off-heap `NativeSlabCache<TKey>` + `[MustUse]`/`FE0205`-protected ref-counted `SlabCachePin` (single `NativeMemory.AlignedAlloc` slab, zero GC payload objects, zero-copy `ReadOnlySpan<byte>` reads, copy-on-write snapshot isolation on pinned updates, per-epoch bitmask + overflow token stale-copy defense hardened via 50× Faultline fuzzing `Seed=365`, and deferred native free on `Dispose()`).
  - Added zero-pinning `Memory<byte>`, `IMemoryOwner<byte>`, and `MemoryPool<byte>` interop on `NativeSlabPool` (`SlabLease.Memory`, `SlabLease.ReadOnlyMemory`, `RentMemory`, `TryRentMemory`, `AsMemoryPool`, and `ActivePins`) backed by pooled per-slot `MemoryManager<byte>` and per-pin `NativeSlabPinToken` instances (0 steady-state allocations, zero GC `GCHandle` pinning, pin-quarantined slot recycling & deferred native free, and hardened against copied `MemoryHandle` double-dispose and direct `MemoryManager.Unpin()`).
- **`Ferrous.Concurrency` (`ConcurrentClockCache<TKey, TValue>`, `SpscRingBuffer<T>`, `WatchChannel`):**
  - Added `ConcurrentClockCache<TKey, TValue>` (bounded, zero-allocation sharded CLOCK cache with lock-free seqlock-validated tear-free reads and tombstone-free backward-shift deletion).
  - Added `SpscRingBuffer<T>` (`SpscProducer<T>`, `SpscConsumer<T>`) wait-free bounded power-of-two ring buffer with 128-byte cache-line-padded cursors, cached peer indices, and zero-alloc single + batch `Span<T>` wraparound transfers.
  - Added `WatchChannel` (`WatchSender<T>`, `WatchReceiver<T>`) single-writer, multi-reader latest-value broadcast channel inspired by `tokio::sync::watch`, built on `PooledValueTaskSource<bool>` with O(1) cancellation unlink and 0 steady-state allocations on uncanceled waits.
- **Faultline `1.6.1` DST Suites:** Added `CachesSimTests`, `SlotMapSimTests`, `SpscRingBufferSimTests`, `WatchChannelSimTests`, `NativeSlabCacheSimTests`, and `NativeSlabMemorySimTests` exercising `Explore`, `ExploreSchedules`, `SweepCancellation`, `AssertProgressAsync`, and `AssertDeterministic` across `net10.0` and `net11.0` (`runtime-async=on`).

### Fixed
- **Adversarial Audit Hardening (`Ferrous.Guard`):**
  - Fixed `NativeSlabCache<TKey>` copy-on-write stale index position after CLOCK backward-shift eviction (re-locates slot by slot identity `FindSlotInIndexLocked`), fixed CLOCK eviction for non-reflexive keys, bounded `blockCount <= 1 << 29`, added pin-counter overflow guard, and added safety-net unmanaged finalizers (`~NativeArena`, `~NativeSlabPool`, `~NativeSlabCache`).
  - Fixed `SlotMap<T>` cross-type `SlotKey` `MapId` collision (moved counter to non-generic `SlotMapIdentity`), added `_version` fail-fast mutation detection + `default`/exhausted guards on `SlotMap<T>.Enumerator`, and capped `Grow()` cleanly at `Array.MaxLength`.
  - Fixed `SmallBuffer<T>.AddRange` self-aliasing UAF/corruption during growth and fixed `default(SmallBuffer<T>)` reference clearing (`ShouldClearOnReturn`).
  - Fixed `NativeArena.AlignOf<T>()` for explicit-size and `LayoutKind.Auto` structs (including C# value tuples), rejected type alignment exceeding arena base alignment, guaranteed padding-byte zeroing on parameterless `Allocate<T>()`, and avoided wasting alignment bytes on zero-length `AllocateBytes(0)`.
  - Fixed `FixedRingBuffer<T>.PhysicalIndex` signed `int` overflow above `int.MaxValue / 2` and rejected overlapping `CopyTo` destinations; added null-key checks and 1-based bucket chaining in `FixedLruCache<TKey, TValue>`.
- **Adversarial Audit Hardening (`Ferrous.Concurrency`):**
  - Fixed `PooledValueTaskSource` / `<T>` wedging in `StateCompleting` when a synchronous continuation throws (`try/finally { FinishCompletion(); }`), lock-guarded `GetResult`/`GetStatus`/`OnCompleted` against double-await and premature consumption, and checked lease state before allocating `OperationCanceledException`.
  - Fixed `WatchChannel` (`WatchState<T>`) per-waiter exception isolation in `WakeBatch`, added `_inModify` re-entrancy guard in `SendModify`/`Send`/`Close`, made `WatchReceiver<T>` version operations atomic under `_gate`, made `MarkChanged()` wake pending waiters immediately, and switched to `UnsafeRegister` + non-blocking `Unregister()` with zero tuple boxing.
  - Fixed `Mutex<T>` recursive lock leak (`LockRecursionException` on re-entry; `TryLock` returns `false`), `OnceLock<T>`/`LazyLock<T>` re-entrant initialization race & factory closure retention, `RwLock<T>.Dispose()` retry safety after `SynchronizationLockException`, `TryRead`/`TryWrite` recursion handling, stale copied guard `.Value` token validation across all 6 sync/async lock guards, and `UnsafeRegister` + non-blocking `Unregister()` in `AsyncMutex<T>`/`AsyncRwLock<T>`.
  - Fixed `TaskScope` rejecting `Spawn`/`WaitAllAsync` once `DisposeAsync()` starts, unconditional drain + `_cts.Dispose()` when a cancellation callback throws, preserving root-cause child failures when `RunAsync` body honors `scope.Token`, atomic `_awaited` handoff in `WaitAllAsync`, consistent `TaskStatus.Canceled` on non-generic `Spawn`, parent/linked token cancellation matching, and event-driven drain without retaining completed tasks; added `.ConfigureAwait(false)` and `TryComplete()` on `TypedChannel`.
  - Fixed `ConcurrentClockCache` / `ClockCacheShard` (`long _seq`, `shardMaxCount <= 1 << 29`, dynamic `_shardShift` making all shards reachable, `try/finally` around seqlock writes) and 128-byte leading + trailing cache-line padding (`Size = 272`) on `SpscRingBuffer<T>`.
- **Adversarial Audit Hardening (`Ferrous.Testing` & `Ferrous.Pedantic`):**
  - Fixed `AllocAssert.AtMostAsync` / `PerOperationAsync` charging `AllocAssert`'s own async state machine / `.NET 11` runtime-async continuation allocation via zero-alloc `TaskAllocRunner`/`ValueTaskAllocRunner`, rejected non-finite `maxBytesPerOp`, and stabilized `CaptureGcCounts()`.
  - Fixed `InterproceduralContractAnalyzer` (`FE0421`/`FE0422`) to normalize extension (`ReducedFrom`) and `partial` (`PartialImplementationPart`) methods, respect catch-all `try/catch` and cold allocation contexts (`throw ...`, `Debug.Assert(...)`), support `[NoThrow]` properties + property/struct-ctor edges, ignore uninvoked lambda throws, and prevent mutual-recursion false positives.
  - Expanded `NoAllocOperationDetector` (`FE0413`) to catch `record class` `with`, anonymous objects, generic `new T()`, `async` local functions/lambdas, empty mutable collection expressions (`List<T> = []`), bound extension delegates, explicit/async/generic `foreach`, and active `[Conditional("TRACE")]` calls while exempting zero-argument `params` (`Array.Empty<T>()`).

## [3.6.1] - 2026-12-04

### Fixed
- **`Ferrous.Guard` (`NativeArena`, `ArenaRef<T>`, `ArenaSlice`):** Assigned every `NativeArena` a process-unique monotonic `ArenaId` (via `Interlocked.Increment`) and embedded it in `ArenaRef<T>` and `ArenaSlice` so resolving a handle minted by arena A through arena B fails fast with `InvalidOperationException` instead of silently reading arena B's memory at the matching generation and offset.
- **`Ferrous.Pedantic` (`FE0413` / `FE0422`):** Flagged all `ToString(...)` overloads returning `string` on non-`string` receivers (including `x.ToString(CultureInfo.InvariantCulture)`, `x.ToString("X")`, `x.ToString("X", CultureInfo.InvariantCulture)`, and `ReadOnlySpan<char>.ToString()`) inside `[NoAlloc]` methods while continuing to exempt zero-alloc `string.ToString(...)`.

### Changed
- **Documentation & XML Docs:** Generalized `NativeArena`, `NativeSlabPool`, and `PooledValueTaskSource` descriptions to domain-neutral systems patterns (parsers, protocol buffers, per-request scratch space, fixed-size I/O/cache buffers, and async completion pipelines).

## [3.6.0] - 2026-12-03

### Added
- **`Ferrous.Pedantic` (`FE0413`, `FE0421`, `FE0422`):**
  - Expanded `[NoAlloc]` (`FE0413` & `FE0422`) via a shared `NoAllocOperationDetector` to flag non-constant string interpolation (exempting `[InterpolatedStringHandler]` targets such as `Span<char>.TryWrite`), non-constant string `+`/`+=` concatenation, LINQ (`Enumerable.*` / `Queryable.*`), interface and reference-enumerator `foreach` loops (exempting arrays, spans, strings, and struct enumerators like `List<T>.Enumerator`), `yield` iterator state machines, non-empty heap collection expressions (exempting `ReadOnlySpan<T>` and `[]`), instance method group delegates (exempting cached static lambdas/method groups), high-confidence allocating BCL methods (`ToArray`, `ToList`, `ToDictionary`, `ToHashSet`, non-`string` `ToString()`, `Task.FromResult`/`Run`/`WhenAll`/`WhenAny`/`Delay`, and allocating `string.*` helpers), and `async Task`/`Task<T>`/`void` or unpooled `async ValueTask`/`ValueTask<T>` methods (permitting `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]`). Exempts cold `throw` expressions, `[Conditional]` calls (`Debug.Assert`), and `[DoesNotReturn]` throw helpers from `[NoAlloc]` (while keeping `FE0421` `[NoThrow]` tracking) and deduplicates direct self-recursive `FE0422` chains (hardened via OSS sweep on `Npgsql`, `Garnet`, and `Markdig`).
  - Upgraded `InterproceduralContractAnalyzer` (`FE0421` & `FE0422`) to compute shortest transitive call chains via BFS (e.g., `Commit() -> AppendEntry() -> FormatKey() (string interpolation)`) and attach the leaf throw/allocation `Location` in `Diagnostic.AdditionalLocations`.
- **`Ferrous.Testing` (`AllocAssert`):**
  - Added async, per-operation budget, and GC-free assertions: `ZeroAsync`, `AtMostAsync`, `PerOperation`, `PerOperationAsync`, `NoGc`, and `NoGcAsync` (using `GC.GetTotalAllocatedBytes(precise: true)` across `await` boundaries, `[OverloadResolutionPriority(1)]` on `Func<ValueTask>` overloads for unambiguous `async () =>` lambdas, and `GC.CollectionCount(0..2)` checks).
- **`Ferrous.Concurrency` (`PooledValueTaskSource`, `PooledValueTaskSource<T>`, `ValueTaskSourcePool`, `ValueTaskSourcePool<T>`):**
  - Added bounded, zero-allocation steady-state reusable `IValueTaskSource` / `IValueTaskSource<T>` primitives backed by `ManualResetValueTaskSourceCore<T>` with mandatory lease-token validation on `TrySetResult`/`TrySetException`/`TrySetCanceled` (blocking stale-producer ABA corruption) and a four-state completion/consumption handoff preventing `Reset()` races against in-flight `SetResult`/`SetException` calls.
- **`Ferrous.Guard` (`NativeArena`, `ArenaRef<T>`, `ArenaSlice`, `NativeSlabPool`, `SlabLease`):**
  - Added `[ThreadConfined]` `NativeArena` (fixed-capacity off-heap bump allocator over `NativeMemory.AlignedAlloc` with O(1) generational `Reset()` / `Dispose()` invalidating stale `ArenaRef<T>` and `ArenaSlice` handles, zero GC scan).
  - Added thread-safe bounded `NativeSlabPool` (cache-line-aligned fixed-size native blocks, O(1) freelist, `[MustUse]`/`FE0205`-protected `SlabLease` with per-slot generation tokens immune to stale copied disposal, and deferred native free when `Dispose()` is called while leases remain active).
- **Faultline `1.6.1` DST Suite (`PooledValueTaskSourceAndAllocatorsSimTests`):**
  - Enabled blanket preemption rewriting on `Ferrous.Guard` alongside `Ferrous.Concurrency` and added `SimRunner.Explore`, `ExploreSchedules` (`MaxPreemptions = 2`), `SweepCancellation`, `SweepException`, `AssertProgressAsync`, and `AssertDeterministic` torture tests covering `PooledValueTaskSource`, `PooledValueTaskSource<T>`, `NativeSlabPool`, and `NativeArena`.

### Fixed
- **`Ferrous.Testing` (`FerrousAnalyzerRegistry`):** Registered `GuardStructCopyAnalyzer` (`FE0205`) in `CompileAssert`'s built-in analyzer registry so compile-fail tests targeting `FE0205` work out of the box.
- **`Ferrous.Guard` (`SlabLease` / `NativeSlabPool`):** Passed `typeof(SlabLease)` to `ObjectDisposedException.ThrowIf` so disposed-lease exceptions report `Ferrous.Guard.SlabLease` rather than `System.String` (caught by Faultline simulation testing).

## [3.5.0] - 2026-12-03

### Added
- **`Ferrous.Ownership` (`FE0205` / `GuardStructCopyAnalyzer`):** New Roslyn analyzer flagging by-value copies of `[MustUse]` disposable guard structs (`AsyncMutexGuard<T>`, `AsyncReadGuard<T>`, `AsyncWriteGuard<T>`, `MutexGuard<T>`, `ReadGuard<T>`, `WriteGuard<T>`, `ScopeGuard`, `RentedBuffer<T>`, `ScopedValue<T>`, and custom `[MustUse]` disposable structs) via local/field assignment, by-value argument passing, `with` expressions, boxing, or tuples, while permitting single-owner `using`, `in`/`ref` borrows, `return`, `out` transfers, and discards. Escalated to `error` under `<FerrousPedantic>true</FerrousPedantic>`.
- **Faultline `1.6.1` Adversarial Simulation Suite:** Upgraded `Faultline`, `Faultline.Analyzers`, `Faultline.Rewriter`, and `Faultline.Testing` from `0.3.2` to `1.6.1` and added `AdversarialFaultlineTests` exercising whole-assembly synchronous preemption-point injection (`<FaultlineInjectPreemptionPoints>true</FaultlineInjectPreemptionPoints>`), bounded-preemption schedule exploration (`SimRunner.ExploreSchedules`), per-await cancellation & exception sweeps (`SimRunner.SweepCancellation` / `SimRunner.SweepException`), liveness assertions (`SimWorld.AssertProgressAsync`), rewriter verification (`SimWorld.AssertAssemblyRewritten`), and chaos profiles (`SimChaosProfiles.RollingRestarts`).

### Fixed
- **`Ferrous.Concurrency` (`AsyncMutex<T>`, `AsyncRwLock<T>`, `Mutex<T>`, `RwLock<T>`):**
  - Attached monotonic acquisition tokens to `AsyncMutexGuard<T>`, `AsyncReadGuard<T>`, `AsyncWriteGuard<T>`, `MutexGuard<T>`, `ReadGuard<T>`, and `WriteGuard<T>` so disposing a stale copied struct guard is always a safe no-op and can never release another holder's lock or corrupt active reader counts (even within the same concurrent read batch).
  - Replaced `Queue<Waiter>` inside `AsyncMutex<T>` and `AsyncRwLock<T>` with an intrusive doubly-linked FIFO waiter queue so canceled waiters are unlinked in O(1) immediately instead of accumulating while a lock is held.
- **`Ferrous.Concurrency` (`TaskScope`):**
  - Fixed `TaskScope.RunAsync(..., cancellationToken)` silently swallowing parent `CancellationToken` cancellation during `WaitAllAsync()` and leaking the disposed internal linked token instead of propagating the caller's `cancellationToken`.
  - Fixed `TaskScope.DisposeAsync()` skipping `Cancel()` and hanging on children spawned after an earlier `WaitAllAsync()` call (resets `_awaited` under `_gate` on new `Spawn`).
- **`Ferrous.Concurrency` (`TypedChannel`):**
  - Fixed `ChannelReceiver<T>.ReceiveAllAsync(ct)` ignoring `CancellationToken` while draining already-buffered items; now checks `cancellationToken.ThrowIfCancellationRequested()` before each `TryRead` so canceled consumers stop immediately without stealing buffered items from sibling consumers.
- **`Ferrous.Http` (`FerrousHttpClientExtensions`):**
  - Fixed `SendAndReadAsync` catching only `TaskCanceledException` instead of base `OperationCanceledException` on internal timeouts when `!cancellationToken.IsCancellationRequested`, and handled invalid response `Content-Type` charsets (`InvalidOperationException` / `NotSupportedException`) cleanly as `HttpError.DeserializationError` (or empty error body on non-2xx `HttpStatus`).

## [3.4.3] - 2026-12-03

### Fixed
- `Ferrous.Pedantic` (`FE0408` / `AsyncPedanticChecker`): Exempted awaited `Task.WhenAny(...)` (including `.ConfigureAwait(...)`) whose awaited result is the winning `Task`, while continuing to flag unwrapped `Task.Factory.StartNew(async () => ...)` and bare unawaited task-returning calls (surfaced via FusionCache `RunUtils.cs`).
- `Ferrous.Pedantic` (`FE0439` / `ArrayPoolSafetyAnalyzer`): Exempted 0-argument `ArrayPool` `.AsSpan()` calls used solely as arguments to `MemoryMarshal.GetReference(...)` (directly or through a local variable), while continuing to flag unsliced spans exposed via `.Length` or other consumers (surfaced via FusionCache `ArrayPoolBufferWriter.cs`).

## [3.4.2] - 2026-12-03

### Added
- **Faultline Analyzers & Deterministic Simulation Test Suite:**
  - Enabled `Faultline.Analyzers` (`0.3.2`, `PrivateAssets="all"`, zero consumer NuGet dependencies) across `src/` via `src/Directory.Build.props`.
  - Added [`tests/Ferrous.Simulation.Tests`](tests/Ferrous.Simulation.Tests/Ferrous.Simulation.Tests.csproj) (`net10.0;net11.0`, `runtime-async=on`) powered by `Faultline`, `Faultline.Testing`, and `Faultline.Rewriter` (`0.3.2`) with multi-seed exploration (`SimRunner.Explore`), optional `FAULTLINE_SEED_MULTIPLIER` deep fuzzing, and bit-for-bit replay assertions (`SimRunner.AssertDeterministic`) covering `AsyncMutex<T>`, `AsyncRwLock<T>`, `TaskScope`, `TypedChannel`, `OnceLock<T>`/`LazyLock<T>`, `ScopeGuard`/`RentedBuffer<T>`, `Instant`, and `Ferrous.Http` over `SimNetwork`.
  - Added wiki guide [Simulation Testing with Faultline](docs/Simulation-Testing-with-Faultline.md) documenting the bugs and `.NET 11` `runtime-async=on` findings uncovered by DST.

### Changed
- **`Ferrous.Concurrency` (`AsyncMutex<T>`, `AsyncRwLock<T>`, `TypedChannel`):**
  - Replaced `AsyncMutex<T>`'s internal `SemaphoreSlim` with a zero-allocation-fast-path FIFO `IValueTaskSource<AsyncMutexGuard<T>>` waiter queue and upgraded `AsyncRwLock<T>` waiters to `IValueTaskSource<T>` (`ManualResetValueTaskSourceCore<T>`), cutting contended heap allocations from 3 objects down to 1 and eliminating `.NET 11` (`runtime-async=on`) `TaskCompletionSource` ThreadPool continuation bounces under custom `SynchronizationContext`s.
  - Implemented `ChannelReceiver<T>.ReceiveAllAsync` directly via `WaitToReadAsync`/`TryRead` so streaming preserves the caller's `SynchronizationContext`.
- **`Ferrous.Results` (`Instant`):**
  - Delegated `Instant.Now()` to `Instant.Now(TimeProvider.System)` so system instants are directly comparable with `Instant.Now(TimeProvider.System)` and transparently virtualizable by `Faultline.Rewriter` (including per-host clock offsets and ppm drift).

### Fixed
- `Ferrous.Concurrency.Analyzers` (`FE0502` / `LockAcrossAwaitAnalyzer`): Restricted tracking to synchronous / thread-affine lock primitives (`Monitor`, `ReaderWriterLockSlim`, `SpinLock`, `Mutex`, `System.Threading.Lock`, and lease wrappers releasing them), removing false positives on async-safe `SemaphoreSlim` gates and async lease wrappers. Also tracked `using` lease disposal across CFG `finally` regions so synchronous locks released by `using` scopes do not leak onto subsequent `await`s.
- `Ferrous.Concurrency.Analyzers` (`FE0508` / `UncancellableAsyncLoopAnalyzer`): Recognized non-default `CancellationToken` arguments (including linked/derived tokens from `CancellationTokenSource.CreateLinkedTokenSource`) forwarded to awaited calls inside infinite async loops while continuing to flag `CancellationToken.None` and `default`.
- `Ferrous.Ownership` (`FE0204` / `CollectionMutationAnalyzer`): Exempted `HashSet<T>.Remove(...)` (supported without enumerator invalidation since .NET Core 3.0 alongside `Dictionary<TKey, TValue>.Remove(...)`) as well as `System.Collections.Concurrent.*` and `System.Collections.Immutable.*` types during `foreach` iteration, while continuing to flag `List<T>`, `Queue<T>`, `Stack<T>`, `SortedSet<T>`, and non-`Remove` mutations on `HashSet<T>`/`Dictionary<TKey, TValue>`.
- `Ferrous.Pedantic` (`FE0408` / `AsyncPedanticChecker`): Suppressed false positives on discarded task-returning helper calls when the callee stores the returned task/`TaskCompletionSource` in a field, property, or collection, attaches a `ContinueWith(..., TaskContinuationOptions.OnlyOnFaulted)` continuation, or delegates to an observing helper; bare `Task.Run(...)` and unobserved async calls continue to report `FE0408`.
- `Ferrous.Pedantic` (`FE0429` / `UncheckedEnumCastAnalyzer`): Suppressed false positives when casting a `private` integral backing field (directly or via `Volatile.Read` / `Interlocked.Exchange` / `Interlocked.CompareExchange`) whose initializer and every write in the declaring type are casts from that same enum type.
- `Ferrous.Pedantic` (`FE0434` / `OwnedDisposableFieldAnalyzer`): Honoured existing `[SuppressMessage]` attributes targeting `CA2213` or `S2930` on the field, containing type, or `Dispose`/`DisposeAsync` methods.
- **`Ferrous.Concurrency` (`AsyncMutex<T>`):** Fixed `Dispose()` hanging pending `LockAsync` waiters forever (now faults them with `ObjectDisposedException`) and fixed `AsyncMutexGuard<T>.Dispose()` throwing `ObjectDisposedException` when the owning mutex was disposed while held.
- **`Ferrous.Concurrency` (`AsyncRwLock<T>`):** Guarded `ReleaseRead()` / `ReleaseWrite()` against state underflow if a value-type guard struct is accidentally copied and double-disposed.
- **`Ferrous.Concurrency` (`TaskScope`):**
  - Fixed concurrent `DisposeAsync()` callers returning before child tasks finish draining (secondary callers now await shared `IValueTaskSource` drain completion).
  - Fixed `TaskScope.RunAsync` body exceptions being masked when a child task also faulted before `DisposeAsync()`.
  - Tightened `OperationCanceledException` classification so unrelated child timeout cancellations are not swallowed as cooperative scope cancellation.
- **`Ferrous.Http` (`FerrousHttpClientExtensions`):** Consolidated request/response handling into a single `SendAndReadAsync<T>` helper so `HttpResponseMessage` is always disposed on non-2xx body read failures and mid-body `HttpRequestException`/`IOException`/`TaskCanceledException` faults return typed `Result.Err(HttpError)`.

## [3.4.1] - 2026-12-02

### Added
- `Ferrous.Tool` (`dotnet fe check`):
  - Added `--warn-only` to override `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` so multi-project repos build all projects to completion during a sweep.
  - Upgraded `--sarif <file>` to emit per-project/per-TFM SARIF logs and merge all `runs` into a single SARIF 2.1.0 output file (preventing parallel build collisions in multi-project and multi-targeted solutions).

## [3.4.0] - 2026-12-02

### Added
- `Ferrous.Analyzers`: New zero-runtime-dependency (`DevelopmentDependency=true`) Roslyn analyzer and code-fix bundle (`Ferrous.Annotations`, `Ferrous.Ownership`, `Ferrous.States`, `Ferrous.Pedantic`, `Ferrous.Concurrency.Analyzers`, `Ferrous.CodeFixes`) with zero transitive dependencies in consumer `.nuspec` files, `<FerrousPedantic>true</FerrousPedantic>` preset support, and an opt-in `EmbeddedAttributesGenerator` (`<FerrousEmbedAttributes>true</FerrousEmbedAttributes>`) that emits `internal` copies of Ferrous analyzer attributes without referencing `Ferrous.Core`.
- `Ferrous.Tool`:
  - Added `dotnet fe check [path] [--pedantic] [--embed-attributes] [--sarif <file>] [-c <config>] [--no-restore] [--no-relax-tests]` to inject bundled Ferrous Roslyn analyzers into any `.csproj` / `.sln` via MSBuild without modifying project files or adding package references.
  - Added `dotnet fe init --analyzers-only` to scaffold a zero-runtime-dependency `Directory.Build.props` referencing `Ferrous.Analyzers` with `PrivateAssets="all"`.

### Fixed
- `Ferrous.Concurrency.Analyzers` (`FE0502` / `LockAcrossAwaitAnalyzer`): Applied `ControlFlowBranch.FinallyRegions` when propagating lock state across CFG edges so locks released in a `try/finally` block before a subsequent `await` (surfaced via Azure Cosmos DB .NET SDK `CpuMonitor.cs`) are no longer flagged as held across `await`.
- `Ferrous.Ownership` (`FE0204` / `CollectionMutationAnalyzer`): Verified receiver identity for field-backed collections in `foreach` loops so mutating the same field on a different instance (e.g., `foreach (var x in this._items) cloned._items.Add(x);`, surfaced via Azure Cosmos DB .NET SDK `PreviousImageRetentionPolicy.cs`) is no longer flagged.
- `Ferrous.Pedantic` (`FE0434` / `OwnedDisposableFieldAnalyzer`): Exempted `SemaphoreSlim` fields when `AvailableWaitHandle` is never accessed (matching .NET/Stephen Toub guidance alongside `Task`/`Task<T>`) and followed same-type helper methods invoked from `Dispose()`/`DisposeAsync()` (surfaced via Azure Cosmos DB .NET SDK `TimerPool.cs`, `Connection.cs`, and `LoadBalancingPartition.cs`).

## [3.3.2] - 2026-12-01

### Fixed
- `Ferrous.Concurrency.Analyzers` (`FE0507` / `ValueTaskSafetyAnalyzer`):
  - Handled `IDeconstructionAssignmentOperation` (`foreach (var (i, task) in items) await task;`, YARP sweep) and `RefKind.Out` arguments (`if (BeginRead(out var vt)) await vt;` in loops, Kestrel sweep) so freshly assigned `ValueTask` locals reset cleanly across loop iterations.
  - Recognized the `else` branch of `if (!vt.IsCompletedSuccessfully)` (Kestrel `MessageBody.cs` pattern) as a valid completion guard before `.Result` / `.GetAwaiter().GetResult()`.
- `Ferrous.Ownership` (`FE0204` / `CollectionMutationAnalyzer`):
  - Exempted concrete `Dictionary<TKey, TValue>.Remove(...)` inside `foreach` loops (supported without enumerator invalidation since .NET Core 3.0; EF Core & Orleans sweeps).
  - Recognized multi-statement mutate-then-`break`/`return`/`throw` blocks inside `foreach` (Kestrel `MetricsExtensions.cs` pattern).

## [3.3.1] - 2026-12-01

### Added
- `Ferrous.Tool`: Generated API documentation pages (`dotnet fe doc`) now include the Ferrous tool version (`vX.Y.Z`) in the page footer, and `.github/workflows/publish-docs.yml` stamps the latest release tag version when building the docs site.
- `samples/Ferrous.OrderBook`: High-throughput concurrent order matching engine and market-data fan-out sample (`net10.0;net11.0`, `<FerrousPedantic>true</FerrousPedantic>`) exercising `TaskScope`, `TypedChannel`, `OnceLock<T>`, `RwLock<T>`, `AsyncRwLock<T>`, `Mutex<T>`, `AsyncMutex<T>`, `ScopeGuard`, `Result<T, E>`, `CheckedMath`, `[Newtype]`, and `[DiscriminatedUnion]` with a built-in load generator and post-run invariant verifier.
- `Ferrous.Concurrency.Tests`: Added dual-TFM (`net10.0` + `net11.0` `runtime-async=on`) `ConcurrencyChaosTests` covering `AsyncRwLock<T>` writer fairness and cancellation storms, `AsyncMutex<T>` contention/disposal, `TaskScope` lock-ordering and concurrent cancel/dispose races, `TypedChannel` MPMC backpressure, and `OnceLock<T>` concurrent factory exception recovery.

### Changed
- `Ferrous.Concurrency`:
  - Rebuilt `AsyncRwLock<T>` (`src/Ferrous.Concurrency/AsyncRwLock.cs`) with a zero-allocation uncontended fast path, non-blocking release (eliminating synchronous `SemaphoreSlim.Wait` in `ReleaseRead`), FIFO writer-fair waiter queue, and clean `ObjectDisposedException` wake-up for pending waiters on `Dispose()`.
  - Hardened `TaskScope` so `Spawn()` invokes user work outside `_gate` (preventing AB/BA lock-ordering deadlocks with `Cancel()`), synchronized `Cancel()` and `DisposeAsync()` against concurrent disposal races, and made `DisposeAsync()` strictly idempotent.
  - Made `AsyncMutex<T>.Dispose()` and `RwLock<T>.Dispose()` strictly thread-safe and idempotent via `Interlocked.Exchange` / `Volatile.Read`.

### Fixed
- `Ferrous.Pedantic` (`FE0436` / `UnconditionalRecursionAnalyzer`): Recognized early-return/throw base-case guards inside preceding statements in a block (Polly & Markdig sweep) and ignored `nameof(...)` (`INameOfOperation`, Orleans sweep) so valid recursive methods and `nameof(Property)` accessors are not flagged as unconditional recursion.
- `Ferrous.Pedantic` (`FE0439` / `ArrayPoolSafetyAnalyzer`): Recognized immediately sliced pooled views (`arr.AsMemory()[..len]`, `arr.AsSpan().Slice(...)`, surfaced via Garnet sweep) as bounded slices.
- `Ferrous.Concurrency.Analyzers` (`FE0507` / `ValueTaskSafetyAnalyzer`): Exempted `task.Preserve().GetAwaiter().GetResult()` (Polly sweep) and recognized preceding early-return/throw guards (`if (!vt.IsCompletedSuccessfully) return ...;`, Quartz.NET sweep) before `.Result` / `.GetAwaiter().GetResult()`.

## [3.3.0] - 2026-12-01

### Added
- `Ferrous.Guard`:
  - `ScopedValue` / `ScopedValue<T>`: `[MustUse]` delegate-free RAII `ref struct` using C# `ref` fields to temporarily overwrite a target variable/field and restore it on scope exit (with `Dismiss()` support).
  - `Mem`: zero-allocation Rust `std::mem`-style `Replace`, `Take`, and `Swap` helpers.
  - `FixedList<T>` & `FixedRingBuffer<T>`: zero-allocation `Span<T>`-backed fixed-capacity list (`TryPush`, `TryPushRange`, `TryPop`, `Clear`) and FIFO circular buffer (`TryEnqueue`, `EnqueueOverwrite`, `TryDequeue`, `TryPeek`, `CopyTo`).
- `Ferrous.Results`:
  - `CowStr` & `CowMemory<T>`: Clone-on-Write borrowed-or-owned string (`ref struct`) and memory slice (`readonly struct`) primitives for zero-allocation fast paths in escaping, normalization, and formatting.
  - `NonEmptyReadOnlySpan<T>` & `NonEmptySpan<T>`: stack-only `[NoDefault]` non-empty span wrappers exposing guaranteed-safe `Head`, `Tail`, and `NonZero<int>` `Length`.
  - `OnceCell<T>`: zero-lock, zero-heap-wrapper `[ThreadConfined]` single-threaded lazy cell (`TryGet`, `Get`, `TrySet`, `GetOrInit`, `Take`), enforced single-threaded at compile time via `FE0500`.
- `Ferrous.Core` + `Ferrous.Unions`:
  - `[InlineVec(Capacity)]` + `InlineVecGenerator` (`FE0104` / `FerrousDiagnostics.InvalidInlineVec`): incremental source generator emitting `[InlineArray]`-backed fixed-capacity value-type collections (`TryPush`, `TryPushRange`, `TryPop`, `AsSpan`, `AsReadOnlySpan`, `Clear`, `ToArray`) for both generic (`partial struct Vec<T>`) and concrete (`[InlineVec(N, typeof(int))]`) structs.
  - Synced `FE0104` into `FerrousDiagnostics`, `FerrousAnalyzerRegistry`, and `dotnet fe init`.

## [3.2.0] - 2026-12-01

### Added
- `Ferrous.Guard`:
  - `RentedBuffer` / `RentedBuffer<T>`: `[MustUse]` stack-allocated RAII wrapper around `ArrayPool<T>` rentals with exact-length `.Span`/`.ReadOnlySpan` slicing, automatic reference clearing on disposal, `RentCleared<T>`, and idempotent double-return protection.
  - `SmallBuffer<T>`: `[MustUse]` Rust `SmallVec`-style `ref struct` backed by an initial caller-provided `stackalloc` `Span<T>` (or initial pooled capacity for reference types) that transparently spills to `ArrayPool<T>` only when capacity is exceeded.
- `Ferrous.Results`:
  - `SpanExtensions`: zero-allocation Rust-style `TrySplitOnce`, `TryRSplitOnce`, `Windows(n)` (`ReadOnlySpanWindows<T>`), and `Chunks(n)` (`ReadOnlySpanChunks<T>` / `SpanChunks<T>`) duck-typed `ref struct` enumerators over `ReadOnlySpan<T>` and `Span<T>`.
  - `Instant`: `[NoDefault] readonly struct` monotonic clock primitive (Rust `std::time::Instant`) wrapping `Stopwatch.GetTimestamp()` or an injected `TimeProvider`, with `Elapsed()`, `DurationSince()`, `SaturatingDurationSince()`, `CheckedDurationSince()`, and `-` subtraction.

## [3.1.1] - 2026-12-01

### Changed
- Updated the Ferrous logo (`assets/logo.png`, `assets/icon.png`) to display `.NET` in the top-left corner in place of `26`.

## [3.1.0] - 2026-11-30

### Added
- `Ferrous.Core`: added `FerrousDiagnostics` static class exposing named `const string` constants for all 70 Ferrous diagnostic IDs (`FE0001`–`FE0508`) for IntelliSense-friendly use in `CompileAssert` and `[SuppressMessage]`.

### Changed
- Migrated all analyzers, source generators, code fixes, CLI (`InitCommand`), `[SuppressMessage]` attributes, and test suites across the repository to reference `FerrousDiagnostics.*` as a single source of truth (zero hardcoded `FE0*` literals in `src/`).

## [3.0.1] - 2026-11-30

### Fixed
- `Ferrous.Pedantic` (`FE0439`): avoided emitting a duplicate use-after-return diagnostic on the same line as a cross-method `ArrayPool<T>` double-return via a helper method.

### Changed
- `Ferrous.Tool`: replaced `[GeneratedRegex]` boilerplate in `SuppressionAuditor` with direct zero-regex scanning and expanded test coverage across `Ferrous.Concurrency.Analyzers`, `Ferrous.Unions`, `Ferrous.Testing`, `Ferrous.Pedantic`, and `Ferrous.Tool` (all packages ≥ 90% line coverage).
- Synced package READMEs, Wiki guides, project site responsive layout, and Music Store case study for `v3.0`.

## [3.0.0] - 2026-11-30

### Added
- **Compile-Time Format, Culture, Time & NativeAOT Safety (`Ferrous.Pedantic`):**
  - `FormatStringSafetyAnalyzer` (`FE0443`): compile-time placeholder/argument arity, skipped-hole, and brace checks on `string.Format` and `ILogger.Log*` templates (Rust `format!`).
  - `CultureInvarianceAnalyzer` (`FE0444`): flags culture-dependent `Parse`, `TryParse`, and `ToString` calls on numeric and date/time types missing an explicit `IFormatProvider` (`CultureInfo.InvariantCulture`).
  - `TimeDisciplineAnalyzer` (`FE0445`): flags ambient wall-clock reads (`DateTime.Now`, `DateTime.Today`, `DateTime.UtcNow`, `DateTimeOffset.Now`, `DateTimeOffset.UtcNow`) in favor of injected `TimeProvider` (Rust `chrono`/`jiff`).
  - `AotJsonSerializationAnalyzer` (`FE0446`): flags reflection-based `JsonSerializer.Serialize*`/`Deserialize*` calls lacking a source-generated `JsonTypeInfo<T>` or `JsonSerializerContext` (Rust `serde`).
- **Rust-Style Derive Generators (`Ferrous.Core` + `Ferrous.Unions`):**
  - `[TypedBuilder]` + `TypedBuilderGenerator` (`FE0102`): zero-allocation `readonly struct` typestate builder chain enforcing that all required constructor parameters or `required` properties are set before `Build()` becomes callable (Rust `bon`/`typed-builder`).
  - `[TryFromEnum]` + `EnumTryFromGenerator` (`FE0103`): zero-allocation `IsDefined` and `TryFrom` (`bool` + `Result<TEnum, TUnderlying>`) companion generator for `FE0429`.
- **Cross-Method Interprocedural Flow Analysis:**
  - Extended `FE0505` (`LockOrderDeadlockAnalyzer`) to detect transitive lock-order deadlock cycles across same-compilation helper calls.
  - Extended `FE0502` (`LockAcrossAwaitAnalyzer`) to track lock acquisitions and releases performed by same-compilation helpers across `await` points.
  - Extended `FE0439` (`ArrayPoolSafetyAnalyzer`) and `FE0419` (`ResourceLeakAnalyzer`) to recognize cross-method `ArrayPool<T>.Return` and `IDisposable.Dispose` ownership handoffs (preventing false leaks while catching post-handoff use-after-return and double-return).
  - Extended `FE0418` (`ImmutabilityAnalyzer`) and `FE0203` (`BorrowAnalyzer`) to enforce deep immutability and lexical borrow non-escape into unannotated same-compilation callees.
- Synced `FE0102`, `FE0103`, and `FE0443`–`FE0446` into `Ferrous.Pedantic.globalconfig`, `FerrousAnalyzerRegistry`, and `dotnet fe init` (67 total `rustc`-style diagnostics).

### Changed
- `Ferrous.Tool`: migrated `ApiDocRenderer` search index serialization from reflection-based `JsonSerializer.Serialize` to zero-reflection `Utf8JsonWriter` (caught by dogfooding `FE0446`).

## [2.8.1] - 2026-11-30

### Changed
- `Ferrous.Tool` (`dotnet fe init`): `--strict` (and new `--props` flag) now also creates or safely updates `Directory.Build.props` with `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<AnalysisLevel>latest-recommended</AnalysisLevel>`, and (under `--strict`) `<FerrousPedantic>true</FerrousPedantic>` so `dotnet fe init --strict` followed by `dotnet fe audit . --suppressions` passes in one step.
- Updated `Ferrous` metapackage description, README, docs, and site to highlight strict `TreatWarningsAsErrors` builds and agentic coding guardrails.

### Fixed
- `Ferrous.Concurrency.Tests`: explicitly load `System.Threading.Tasks.Parallel`, `ThreadPool`, and `Thread` metadata references in `ConcurrencyV25Tests.AnalyzeAsync` to eliminate test-order flakiness when `Parallel.For` ran before another test loaded `System.Threading.Tasks.Parallel.dll`.

## [2.8.0] - 2026-11-30

### Added
- `Ferrous.Concurrency.Analyzers`:
  - `ValueTaskSafetyAnalyzer` (`FE0507`): flags double-`await` / reuse after `await` or `.AsTask()`, storing `ValueTask`/`ValueTask<T>` in fields or properties, and unguarded `.Result` / `.GetAwaiter().GetResult()` calls (even in synchronous code).
  - `UncancellableAsyncLoopAnalyzer` (`FE0508`): flags `while (true)` / `for (;;)` async loops that ignore an in-scope `CancellationToken`.
- `Ferrous.Pedantic`:
  - `UnmanagedMemorySafetyAnalyzer` (`FE0442`): CFG-based leak, double-free, and use-after-free checks for `NativeMemory.Alloc*`/`Free*`, `Marshal.AllocHGlobal`/`AllocCoTaskMem`/`Free*`, and `GCHandle.Alloc`/`Free`.
- `Ferrous.Tool` (`dotnet fe audit`):
  - Added `--suppressions` agentic guardrail flagging unjustified `#pragma warning disable FE*`, blanket `#pragma warning disable`, and `[SuppressMessage(..., "FE*")]` without a real `Justification`.
  - Added `--format json` and `--format sarif` (SARIF 2.1.0) machine-readable output for CI gates and agentic toolchains.
- Synced `FE0442`, `FE0507`, and `FE0508` into `Ferrous.Pedantic.globalconfig`, `CompileAssert`, and `dotnet fe init`.

## [2.7.0] - 2026-11-30

### Added
- `Ferrous.Pedantic`: added 4 modern .NET memory, `Span<T>`, `Memory<T>`, and pool safety analyzers:
  - `MemoryPoolSafetyAnalyzer` (`FE0438`): detects `IMemoryOwner<T>.Memory` and `MemoryHandle.Pointer` escaping their owning `using` / `Dispose()` scope (use-after-free / use-after-unpin, Rust `E0597`).
  - `ArrayPoolSafetyAnalyzer` (`FE0439`): CFG-based `ArrayPool<T>.Rent`/`Return` lifecycle analyzer detecting use-after-return (including derived `Span<T>`/`Memory<T>`), double-return, and unsliced 0-arg `.AsSpan()`/`.AsMemory()` over oversized pooled buffers.
  - `ReadOnlyMemorySafetyAnalyzer` (`FE0440`): flags `MemoryMarshal.AsMemory(ReadOnlyMemory<T>)`, `MemoryMarshal.CreateSpan(MemoryMarshal.GetReference(ReadOnlySpan<T>))`, and `Unsafe.AsRef(MemoryMarshal.GetReference(ReadOnlySpan<T>))` breaking read-only immutability.
  - `InlineArraySafetyAnalyzer` (`FE0441`): flags by-value parameters of C# 12+ `[InlineArray(N)]` structs (`N >= 4`) that copy the entire inline buffer on the stack.
- Synced `FE0438`–`FE0441` into `Ferrous.Pedantic.globalconfig`, `CompileAssert`, and `dotnet fe init`.

### Changed
- `Ferrous.Pedantic`:
  - Extended `FE0430` (`MemorySafetyAnalyzer`) to flag non-constant, unguarded `stackalloc T[len]` outside loops (`StackOverflowException` hazard).
  - Extended `FE0419` (`ResourceLeakAnalyzer`) to track factory-created `MemoryHandle` (`Memory<T>.Pin()`) and `IMemoryOwner<T>` (`MemoryPool<T>.Rent(...)`) leaks.
  - Extended `FE0420` (`IndexingSafetyAnalyzer`) to flag unchecked `Span<T>`/`ReadOnlySpan<T>`/`Memory<T>`/`ReadOnlyMemory<T>` `.Slice(...)` and range indexing inside `[NoThrow]` / `Result`-returning methods.
  - Extended `FE0410` (`PedanticSafetyAnalyzer`) to flag throwing `Span<T>.CopyTo(dest)` / `ReadOnlySpan<T>.CopyTo(dest)` inside `[NoThrow]` / `Result`-returning methods (suggesting `TryCopyTo`).
- `Ferrous.Concurrency.Analyzers`: extended `FE0500` to flag mutable `System.Memory<T>` captured across thread boundaries (while allowing `ReadOnlyMemory<T>`).

## [2.6.0] - 2026-11-30

### Added
- `Ferrous.Pedantic`: added 8 new Rust-level analyzers:
  - `MemorySafetyAnalyzer` (`FE0430` dangling `fixed` pointer escape / `stackalloc` in loops; `FE0431` unsafe `Unsafe.As` / `MemoryMarshal.Cast` layout or reference-type reinterpretation).
  - `DivisionSafetyAnalyzer` (`FE0432` unguarded integer `/` and `%` in `[NoThrow]`, `Result`-returning, or `[Checked]` scopes).
  - `EqualityAndHashAnalyzer` (`FE0433` mutable members read in `GetHashCode()` / `clippy::mutable_key_type`; `FE0437` `struct` hash keys missing `IEquatable<T>`).
  - `OwnedDisposableFieldAnalyzer` (`FE0434` owned `IDisposable`/`IAsyncDisposable` fields not disposed by their containing type).
  - `WildcardMatchArmAnalyzer` (`FE0435` opt-in `clippy::wildcard_enum_match_arm` for enums, `[Closed]`/`closed`, and `[DiscriminatedUnion]`).
  - `UnconditionalRecursionAnalyzer` (`FE0436` `clippy::unconditional_recursion`).
- `Ferrous.Concurrency.Analyzers`: added 2 new concurrency analyzers:
  - `LockOrderDeadlockAnalyzer` (`FE0505` whole-compilation static lock-order inversion / deadlock cycle detection across `lock`, `Mutex<T>`, `AsyncMutex<T>`, `RwLock<T>`, `AsyncRwLock<T>`, and `System.Threading.Lock`).
  - `CancellationPropagationAnalyzer` (`FE0506` dropped `CancellationToken` propagation on awaited calls in `async` methods).
- `Ferrous.CodeFixes`: added `ExtendedSafetyCodeFixProvider` (`FE0405` generate private `Lock`, `FE0406` `Option.FromNullable`/`ArgumentNullException`, `FE0411` `throw;`, `FE0412` add `readonly` to struct member, `FE0416` float epsilon tolerance, `FE0428` `ImmutableArray`/`ImmutableDictionary`/`ImmutableHashSet`), added `FE0302` capture fix in `TypestateCodeFixProvider`, and added `Add 'await'` (+ `async Task`) fix for `FE0408` in `PedanticCodeFixProvider` — bringing total IDE quick-fix coverage to **25 diagnostics**.
- `Ferrous.Testing`: added `CompileAssert.VerifySpans(...)` (`[|...|]` exact-span diagnostic assertions) and `CompileAssertOptions.AllowUnsafe`.
- Synced all new analyzers into `Ferrous.Pedantic.globalconfig`, `CompileAssert` (via `FerrousAnalyzerRegistry`), and `dotnet fe init`, and enabled `Ferrous.Concurrency.Analyzers` dogfooding across `Ferrous.Results`, `Ferrous.Concurrency`, `Ferrous.Http`, `Ferrous.AspNetCore`, and `Ferrous.EntityFrameworkCore`.

### Changed
- `Ferrous.Ownership` (`BorrowAnalyzer`): deepened `FE0202` with multi-statement `ref` / `ref readonly` local aliasing checks, and deepened `FE0203` with local-alias escape tracking and collection-store escape detection.
- `Ferrous.Pedantic` (`ImmutabilityAnalyzer`): deepened `FE0418` with local alias tracking, `ref`/`out`/`[BorrowMut]` argument passing checks, and non-`readonly` struct method checks.
- `Ferrous.Pedantic` (`InterproceduralContractAnalyzer`): expanded `FE0421`/`FE0422` call-graph summarization to same-compilation `public`/`protected` non-virtual and sealed methods.

## [2.5.0] - 2026-11-30

### Added
- `Ferrous.Ownership`: added `CollectionMutationAnalyzer` (`FE0204`) flagging collection mutation while a `CollectionsMarshal.AsSpan` / `GetValueRefOrNullRef` borrow or `foreach` enumerator is live (Rust `E0502`).
- `Ferrous.Pedantic`: added `UncheckedEnumCastAnalyzer` (`FE0429`) flagging unchecked non-constant integer-to-`enum` casts on non-`[Flags]` enums without an `Enum.IsDefined` guard (Rust `TryFrom` for enums).
- `Ferrous.Concurrency.Analyzers`: added `DisposedBeforeAwaitAnalyzer` (`FE0504`) flagging `using` / `await using` resources passed into an unawaited `Task`/`ValueTask` returned from a non-`async` method (Rust lifetime `E0597`).
- `Ferrous.CodeFixes`: added `ClippyAndConcurrencyCodeFixProvider` (`FE0425` strip needless `.ToList()`/`.ToArray()` and `.Count() > 0` → `.Any()`, `FE0427` rewrite guarded `.Unwrap()`/`.UnwrapErr()` to `TryGetOk`/`TryGetValue`/`TryGetErr`, `FE0503` rewrite detached `Task.Run(...)` → `<scope>.Spawn(...)`); upgraded `PedanticCodeFixProvider` so `FE0400` scaffolds `switch` statements, `[Closed]`/`closed` hierarchies, and `[DiscriminatedUnion]` types, and `FE0401` offers `Match(...)` and early-return `?`-style error propagation inside `Result`-returning methods.
- Synced `FE0204`, `FE0429`, and `FE0504` into `Ferrous.Pedantic.globalconfig`, `CompileAssert`, and `dotnet fe init`.

### Changed
- `Ferrous.Concurrency.Analyzers`: hardened `FE0500` with mutable-capture data-race detection across thread boundaries (allowing `Interlocked`), bounded recursive `!Send` field propagation through user structs/classes, and `TaskFactory.StartNew` / `ChannelWriter<T>.WriteAsync`/`TryWrite` coverage; hardened `FE0501` to also flag mutable `static` auto-properties (`get; set;`) and mutable-collection `static` properties.
- `Ferrous.Pedantic`: hardened `ResourceLeakAnalyzer` (`FE0419`) to also track `System.IAsyncDisposable` (`await using var`) leaks.

## [2.4.2] - 2026-11-30

### Changed
- Pointed NuGet `<PackageProjectUrl>` (including `Ferrous.Templates`), package README links, root README logo link, and `dotnet fe doc` footer homepage link to `https://ferrous.westness.cc/` while keeping `<RepositoryUrl>` pointed at GitHub.

## [2.4.1] - 2026-11-30

### Fixed
- `README.md`: replaced raw HTML logo markup (`<p>`/`<img>`) with pure Markdown referencing `assets/icon.png` so the package README renders the logo properly on NuGet.org.

## [2.4.0] - 2026-11-30

### Added
- `Ferrous.Results`: added sync and async railway combinators (`Ensure`, `Tap`, `TapErr`, `Zip`, `BindAsync`, `MapAsync`, `MapErrAsync`, `EnsureAsync`, `TapAsync`) plus async LINQ `Select`/`SelectMany` comprehension on `Task<Result<T, TError>>`.
- `Ferrous.Http`: new zero-dependency, NativeAOT-compatible outbound HTTP package with zero-boxing `[DiscriminatedUnion]` `HttpError` (`NetworkError`, `Timeout`, `HttpStatus`, `DeserializationError`) and `GetResultAsync<T>`, `PostResultAsync<TReq, TRes>`, `PutResultAsync<TReq, TRes>`, `DeleteResultAsync`, and `GetStringResultAsync` (including `JsonTypeInfo<T>` AOT overloads).
- `Ferrous.Pedantic`: added `MutableCollectionPropertyAnalyzer` (`FE0428`) flagging mutable collection properties (`List<T>`, `Dictionary<K, V>`, `HashSet<T>`, `T[]`, etc.) exposed on `record` or `[Immutable]` types; synced into `Ferrous.Pedantic.globalconfig`, `dotnet fe init`, and `CompileAssert`.
- `Ferrous.Tool`: added `dotnet fe bench [path] [--filter <pattern>] [--dry-run]` for locating and running BenchmarkDotNet suites in Release mode.

## [2.3.1] - 2026-11-30

### Fixed
- `Ferrous.Testing`: bundled the 6 Ferrous analyzer/generator assemblies (`Ferrous.Annotations`, `Ferrous.Concurrency.Analyzers`, `Ferrous.Ownership`, `Ferrous.Pedantic`, `Ferrous.States`, `Ferrous.Unions`) into `lib/net10.0/` and `lib/net11.0/` of `Ferrous.Testing.nupkg` so `CompileAssert` works out-of-the-box for external NuGet consumers.

## [2.3.0] - 2026-11-30

### Added
- `Ferrous.AspNetCore`: added `FerrousOpenApiSchemaTransformer` and `OpenApiOptions.AddFerrousOpenApi()` (`.NET 10+` `Microsoft.AspNetCore.OpenApi`) so `[Newtype]`, `NonEmptyString`, `NonZero<T>`, and `[DiscriminatedUnion]` render clean primitive/schema definitions in OpenAPI documents, plus end-to-end `TestServer` HTTP pipeline tests.
- `Ferrous.EntityFrameworkCore`: added `AutoNewtypeValueConverter<TNewtype, TUnderlying>` and `ModelConfigurationBuilder.UseFerrousNewtypes(...)` / `.UseFerrousNewtypes<TMarker>()` for zero-boilerplate `[Newtype]` discovery across assemblies, plus real SQLite relational query translation tests.
- `Ferrous.Testing`: added `PropAssert.ForAllAsync<T>` / `ForAllAsync<T1, T2>` (with async counterexample shrinking), 3-arg `PropAssert.ForAll<T1, T2, T3>`, and `Gen.Decimal`, `Gen.Guid`, `Gen.DateTimeOffset`, `Gen.Newtype`, and `Gen.OneOfGen` combinators.
- `Ferrous.CodeFixes`: added `FerrousStructuralMigrationRefactoringProvider` with two new `Ctrl+.` IDE refactorings — converting `abstract record` hierarchies → `[DiscriminatedUnion]` and `lock (_gate)` + protected field → `Mutex<T>` — plus `async Task<T>`/`Task<T?>` and expression-bodied `T?` support in `FerrousMigrationRefactoringProvider` (all round-trip compile-verified via `CompileAssert.Succeeds`).
- `Ferrous.Tool` (`dotnet fe migrate`): expanded `--report` and `--apply` to detect and safely rewrite sync-over-async `.Result` and `.GetAwaiter().GetResult()` inside `async` methods to `await`.

### Fixed
- `Ferrous.Unions` (`NewtypeGenerator`): routed generated `IParsable<T>` forwarding through constrained generic helpers (`ParseCore<T>` / `TryParseCore<T>`) so `[Newtype(typeof(string))]`, `[Newtype(typeof(bool))]`, and other types with explicit `IParsable<T>` implementations compile and bind cleanly in ASP.NET Core Minimal APIs.

## [2.2.0] - 2026-11-30

### Added
- `Ferrous.AspNetCore`: new opt-in ASP.NET Core Minimal API integration package with `Result<T, TError>.ToHttpResult(...)`, `ToProblemResult(...)`, `Option<T>.ToHttpResult(...)` (RFC 7807 `ProblemDetails` with `ContextError` `errorChain` support), and zero-reflection `FerrousResultEndpointFilter` / `.WithFerrousResults()`.
- `Ferrous.EntityFrameworkCore`: new opt-in EF Core integration package with `NonEmptyStringConverter`, `NonZeroConverter<T>`, reflection-free `NewtypeValueConverter<TNewtype, TUnderlying>`, `ModelConfigurationBuilder.UseFerrousConventions()`, `.HasNewtypeConversion(...)`, and `FirstOrOptionAsync` / `FirstOrErrAsync` / `SingleOrOptionAsync` / `SingleOrErrAsync` query helpers.
- `Ferrous.Results`: added non-generic `IResultValue` and `IOptionValue` interfaces (explicitly implemented on `Result<T, TError>` and `Option<T>`) for zero-reflection, NativeAOT-compatible framework integration.
- `Ferrous.Testing`: added zero-dependency `proptest`-style property-based testing with `Gen<T>` combinators (`Int`, `Long`, `Bool`, `Double`, `String`, `NonEmptyString`, `NonZeroInt`, `Option`, `Result`, `OneOf`, `List`, `Select`, `Where`) and `PropAssert.ForAll(...)` with deterministic seed replay and automatic counterexample shrinking.
- `Ferrous.CodeFixes`: added `FerrousMigrationRefactoringProvider` (`Ctrl+.` IDE refactorings in VS, VS Code, and Rider) to convert throwing methods → `Result<T, string>`, nullable-returning methods (`T?`) → `Option<T>`, and primitive parameters → `[Newtype(typeof(T))]` structs.
- `Ferrous.Tool`: added `dotnet fe migrate [path] [--report | --apply]` for progressive C# → Ferrous migration audits and safe mechanical upgrades.

## [2.1.0] - 2026-11-30

### Added
- `Ferrous.Pedantic`: added `ClippyParityAnalyzer` with `FE0423` (oversized `[DiscriminatedUnion]` struct), `FE0424` (`NotImplementedException` stubs), `FE0425` (needless `.ToList()`/`.ToArray()`/`.Count() > 0`), `FE0426` (stray `Console.Write*` in class libraries), and `FE0427` (unnecessary `.Unwrap()` inside `IsOk`/`IsSome`/`IsErr` guards); relaxed `FE0424` and `FE0426` automatically in test projects.
- `Ferrous.Concurrency.Analyzers`: added `DetachedTaskAnalyzer` (`FE0503`) flagging detached `Task.Run(...)` calls when a `TaskScope` is in scope.
- `Ferrous.CodeFixes`: added `SafetyCodeFixProvider` with 7 new one-click IDE fixes (`FE0407` `async void` → `async Task`, `FE0409` sync-over-async → `await`, `FE0414`/`FE0415` wrap in `checked(...)`, `FE0417` insert `// SAFETY:` stub, `FE0420` `col[i]` → `col.Get(i)`, and `FE0501` wrap mutable `static` in `Mutex<T>`).
- `Ferrous.Results`: added `anyhow`-style `ContextError` and `.WithContext(...)` / `.WithContextAsync(...)` error-chaining extensions (zero allocation on `Ok`).
- `Ferrous.Core` & `Ferrous.Unions`: added `[Instrument]` attribute and `InstrumentGenerator` emitting zero-reflection `System.Diagnostics.ActivitySource` spans with automatic parameter tagging (like Rust's `#[tracing::instrument]`).
- `Ferrous.Tool` (`dotnet fe doc`): added clickable cross-page `<see cref="..."/>` hyperlinks, `<inheritdoc />` resolution from base types/interfaces, and `--watch` live-rebuild mode.

## [2.0.0] - 2026-11-30

### Added
- `Ferrous.Concurrency`: added structured concurrency `TaskScope` (`await using var scope = new TaskScope()` / `TaskScope.RunAsync(...)`, compiled with `.NET 11` `runtime-async=on` on `net11.0`) guaranteeing every spawned child task completes or is cooperatively cancelled and drained before leaving scope, with fail-fast sibling cancellation and dynamic child spawning.
- `Ferrous.Pedantic`:
  - Added `IndexingSafetyAnalyzer` (`FE0420`, `clippy::indexing_slicing`) flagging unchecked array/list/span/string indexing inside `[NoThrow]` or `Result`-returning methods while recognizing proven-in-bounds `for` loops, `if` guards, `(uint)` range checks, and early-return guards.
  - Added `InterproceduralContractAnalyzer` (`FE0421` transitive throwing helper calls inside `[NoThrow]`/`Result` methods; `FE0422` transitive allocating helper calls inside `[NoAlloc]` methods).
  - Synced `FE0420`–`FE0422` into `Ferrous.Pedantic.globalconfig` and `dotnet fe init`.
- `Ferrous.Ownership`: added cycle-safe inter-procedural `[Consuming]` / `[ConsumesSelf]` forwarding summaries so unannotated same-compilation helper methods that forward parameters to consuming sinks automatically propagate `FE0200` move checks back to callers, plus explicit `try`/`finally` move-tracking test coverage.

## [1.7.4] - 2026-11-30

### Added
- `Ferrous.Tool` (`dotnet fe doc`): added zero-JS, Roslyn-powered build-time C# syntax highlighting (`SyntaxFactory.ParseTokens`) with GitHub Dark and GitHub Light token themes across type declarations, union variants, member signatures, and `<example><code>` blocks.

## [1.7.3] - 2026-11-30

### Changed
- `Ferrous.Tool` (`dotnet fe doc`): added full XML documentation parsing (`<summary>`, `<remarks>`, `<value>`, `<typeparam>`, `<param>`, `<returns>`, `<exception>`, `<example><code>`, and inline `<c>`/`<see>`/`<paramref>`/`<typeparamref>` formatting), full type declaration signatures with constraints, `public const` / `field` extraction, and grouped `rustdoc`-style member cards.

## [1.7.2] - 2026-11-30

### Changed
- `Ferrous.Tool` (`dotnet fe doc`): removed hardcoded `Fe` header badge, added optional `--logo <file>` flag (emitting topbar logo and `<link rel="icon">`), and switched CSS/JS assets to content-fingerprinted filenames (`styles.<hash>.css`, `search.<hash>.js`) for reliable cache invalidation.

## [1.7.1] - 2026-11-30

### Changed
- `Ferrous.Tool` (`dotnet fe doc`): added sticky collapsible left-hand namespace/type outline sidebar, system-aware light/dark theme toggle (saving overrides to `localStorage` and resetting when returning to system theme), responsive mobile slide-over drawer and scrollable tables, themed scrollbars, footer attribution, and SHA-256 cache-busting query strings for CSS/JS assets.

## [1.7.0] - 2026-11-30

### Added
- `Ferrous.Testing`: new test-utility package providing:
  - `CompileAssert.Succeeds(...)` / `CompileAssert.Fails(code, "FE0200", ...)` (`trybuild`-style in-memory Roslyn compile-fail testing with all Ferrous generators and analyzers pre-wired).
  - Framework-agnostic `Result` / `Option` assertion extensions (`AssertOk()`, `AssertErr()`, `AssertSome()`, `AssertNone()`) compatible with xUnit, NUnit, MSTest, and TUnit.
  - `AllocAssert.Zero(...)` and `AllocAssert.AtMost(...)` using `GC.GetAllocatedBytesForCurrentThread()` as a unit-test companion to `[NoAlloc]`.
- `Ferrous.Tool`:
  - Added `dotnet fe doctest [path]` to extract, compile, and execute `/// <example><code>` XML doc blocks and fenced ` ```csharp ` Markdown blocks (supporting `no_run`, `ignore`, and `compile_fail(FE...)`), plus unified `dotnet fe test [path]`.
  - Added `dotnet fe doc [path] [--output <dir>] [--title <name>] [--open]` zero-config static HTML API docs builder with client-side search, Ferrous attribute badges, `[DiscriminatedUnion]` variant tables, `[Newtype]` wrapper cards, and embedded Mermaid `[Typestate]` graphs.
  - Extended `dotnet fe audit` with `--lockfile`, `--semver`, `--aot`, and `--cve` supply-chain and AOT hygiene checks.
- `Ferrous.Templates`: added `dotnet new ferrous` template pre-wired with `Directory.Build.props`, Central Package Management, lockfile restore, NativeAOT/trimming readiness, and `<FerrousPedantic>true</FerrousPedantic>`.

## [1.6.0] - 2026-11-30

### Added
- `Ferrous.Core`: added `[ErrorMessage("...")]` attribute for `thiserror`-style error union formatting.
- `Ferrous.Results`: added zero-allocation refined value primitives (`NonZero<T>`, `NonEmptyString`, `NonEmptyList<T>`) and bounds-safe `.Get(index)` / `.Get(key)` collection extensions returning `Option<T>`.
- `Ferrous.Unions`:
  - Extended `[DiscriminatedUnion]` with `[ErrorMessage("...")]` (`FormatError()`) and automatic implicit `From` conversion operators for unique single-parameter payload variants.
  - Extended `[Newtype]` with smart-constructor `TryCreate(...)` generation when `TryValidate(T, out string)` is declared.
- `Ferrous.Concurrency`: added data-owning `RwLock<T>` (`ref struct ReadGuard<T>` / `WriteGuard<T>`), `AsyncRwLock<T>` (`.NET 11` `runtime-async=on`), `OnceLock<T>`, `LazyLock<T>`, and split-capability `TypedChannel` (`ChannelSender<T>` with `[ConsumesSelf] Complete()` / `ChannelReceiver<T>`).
- `Ferrous.CodeFixes`: added IDE quick-fixes for `FE0408` (explicit `_ = ` discard), `FE0410` (`.First()` → `.FirstOrDefault()`, etc.), and `FE0419` (`var` → `using var`).
- `Ferrous.Pedantic`: added automatic `<IsTestProject>true</IsTestProject>` relaxation for `FE0401` and `FE0406` via `Ferrous.Pedantic.TestRelaxation.globalconfig` (opt-out with `<FerrousRelaxInTests>false</FerrousRelaxInTests>`).

## [1.5.0] - 2026-11-30

### Added
- `Ferrous.Core`: added `[Newtype(typeof(T))]` and `[Immutable]` attributes, plus `GenerateJsonConverter` option on `[DiscriminatedUnion]`.
- `Ferrous.Unions`:
  - Added `NewtypeGenerator` (`FE0101`) emitting zero-overhead `[Newtype]` `readonly partial struct` wrappers with `IEquatable<T>`, `IComparable<T>` (plus `<`/`<=`/`>`/`>=`), `IParsable<T>`, `ISpanFormattable`, `[NoDefault]`, and NativeAOT-safe `System.Text.Json` converters.
  - Added optional NativeAOT-safe discriminator-tagged `System.Text.Json` converter generation (`[DiscriminatedUnion(GenerateJsonConverter = true)]`) for both struct and `abstract partial record` unions.
- `Ferrous.Pedantic`:
  - Added `ImmutabilityAnalyzer` (`FE0418`) enforcing deep immutability on `[Immutable]` parameters, fields, and properties.
  - Added `ResourceLeakAnalyzer` (`FE0419`) CFG-based leak detection for un-disposed `ScopeGuard` and locally created `IDisposable` handles on exit and early-return paths.
- `Ferrous.Tool`: upgraded `dotnet fe expand` to include `[Newtype]` + JSON converters, added `dotnet fe graph --write <file>` to update embedded Mermaid blocks in Markdown, added `dotnet fe audit --packages [--allow-licenses ...]` for pinned version & SPDX license checks, and synced `FE0418`/`FE0419` into `dotnet fe init` and `Ferrous.Pedantic.globalconfig`.

## [1.4.0] - 2026-11-30

### Added
- `Ferrous.Core`: added `[NoAlloc]`, `[Checked]`, and `[Closed]` attributes.
- `Ferrous.Results`: added zero-allocation generic-math `CheckedMath` (`CheckedAdd`, `CheckedSub`, `CheckedMul`, `CheckedDiv`, `SaturatingAdd`, `SaturatingSub`, `SaturatingMul`).
- `Ferrous.Pedantic`:
  - Extended `FE0400` to `[Closed]` and C# 15 native `closed` (`System.Runtime.CompilerServices.IsClosedTypeAttribute`) `abstract` class/record hierarchies.
  - Added `PedanticSafetyAnalyzer` (`FE0410` throwing BCL calls in `[NoThrow]`/`Result`, `FE0411` swallowed `catch` blocks, `FE0412` hidden defensive struct copies, `FE0413` `[NoAlloc]` heap/boxing/capture/params checks, `FE0414` unchecked arithmetic in `[Checked]` scopes, `FE0415` lossy/sign-changing numeric casts, `FE0416` float `==`/`!=` and float hash keys, `FE0417` undocumented/overbroad `unsafe` & `// SAFETY:` comments).
- `Ferrous.Concurrency.Analyzers`: added `LockAcrossAwaitAnalyzer` (`FE0502`) CFG check flagging `SemaphoreSlim`, `ReaderWriterLockSlim`, or `Monitor` locks held across `await`.
- `Ferrous.CodeFixes`: added `PedanticCodeFixProvider` quick-fixes for `FE0400` (scaffold missing enum switch arms), `FE0401` (replace `.Unwrap()` with `.UnwrapOr(default)`), and `FE0403` (convert capturing `ScopeGuard.Defer` to stateful static lambda).
- `Ferrous.Tool` & `Ferrous.Pedantic.globalconfig`: synced `FE0410`–`FE0417` and `FE0502`.

## [1.3.3] - 2026-11-30

### Added
- Added the Ferrous `Fe / 26` logo (`assets/logo.png`, `assets/icon.png`) to the README, Wiki, and all NuGet packages via `<PackageIcon>`.

## [1.3.2] - 2026-11-30

### Removed
- `Ferrous.Core`: removed `TerminalStateAttribute` in favor of `[Typestate(IsTerminal = true)]`.

## [1.3.1] - 2026-11-30

### Added
- `Ferrous.Core`, `Ferrous.States`, `Ferrous.Tool`: added `IsTerminal` property to `[Typestate]` (`[Typestate(IsTerminal = true)]`) for symmetry with `IsInitial` (while retaining `[TerminalState]` compatibility).

## [1.3.0] - 2026-11-30

### Added
- `Ferrous.Core`: added `[ThreadConfined]`, `[Borrow]`, `[BorrowMut]`, `[NoDefault]`, and `[TerminalState]` attributes.
- `Ferrous.Concurrency`: added data-owning `Mutex<T>` (backed by `System.Threading.Lock` + `ref struct MutexGuard<T>`) and `AsyncMutex<T>` (`ValueTask`-based async locking compiled with `.NET 11` `runtime-async=on` on `net11.0`).
- `Ferrous.Concurrency.Analyzers`: added `FE0500` (`[ThreadConfined]` / `!Send` capture across thread boundaries) and `FE0501` (unsynchronized mutable `static` fields and `static readonly` mutable collections/arrays).
- `Ferrous.Ownership`: added `BorrowAnalyzer` with `FE0202` (aliasing-XOR-mutability conflicts on `[Borrow]`/`[BorrowMut]`/`ref`) and `FE0203` (borrowed parameter escape via return, field/property store, or closure capture).
- `Ferrous.States`: added `FE0303` CFG-based leak detection for non-terminal `[Typestate]` locals dropped without transitioning, being consumed, or being returned, paired with `[TerminalState]`.
- `Ferrous.Pedantic`: generalized `FE0404` to `[NoDefault]` structs (including uninitialized arrays) and added `FE0405` (unsafe `lock (this)` / `typeof` / `string`), `FE0406` (null-forgiving `!` operator), `FE0407` (`async void`), `FE0408` (unawaited `Task`/`ValueTask`), and `FE0409` (sync-over-async blocking in `async` methods), synced into `Ferrous.Pedantic.globalconfig`.
- `Ferrous.Tool`: updated `dotnet fe graph` to render `[TerminalState]` transitions (`State --> [*]`) and flag non-terminal dead-end states, and synced `dotnet fe init` with all new diagnostic IDs.
- Build: enabled `.NET 11` runtime async (`<Features>runtime-async=on</Features>`) for all `net11.0` targets via root `Directory.Build.targets`.

## [1.2.0] - 2026-11-30

### Changed
- Ferrous is the new name for this project; diagnostics use the `FE` prefix and the CLI is `dotnet fe`.

## [1.1.1] - 2026-11-29

### Changed
- Shortened `Ferrous.Tool` command name to `dotnet-fe` (`dotnet fe expand/graph/init/audit`).

## [1.1.0] - 2026-11-29

### Added
- `Ferrous.Core`: added `[Exhaustive]` and `[NoThrow]` attributes.
- `Ferrous.Pedantic`: Clippy-style pedantic Roslyn analyzer suite (`FE0400` exhaustive enums, `FE0401` unwrap/expect used, `FE0402` throw in Result/NoThrow, `FE0403` capturing `ScopeGuard.Defer` closure, `FE0404` uninitialized `Result`/union `default`) plus `<FerrousPedantic>true</FerrousPedantic>` MSBuild preset, bundled in the `Ferrous` metapackage.
- `Ferrous.Tool`: `dotnet fe` .NET CLI tool (`expand`, `graph`, `init [--strict]`, `audit`).
- `Ferrous.Results`: async combinators (`MapAsync`, `AndThenAsync`, `OrElseAsync`, `MatchAsync`), LINQ query comprehension (`Select`, `SelectMany`), and NativeAOT-safe `System.Text.Json` converters (`OptionJsonConverter<T>`, `ResultJsonConverter<T, TError>`).
- `Ferrous.Unions`: recursive `abstract partial record` (class-backed) discriminated unions and generic struct union support.
- `Ferrous.Ownership`: local alias tracking (`var b = a; Consume(a); Use(b);`) and `out`-parameter revival.

## [1.0.2] - 2026-11-29

### Added
- `Ferrous.CodeFixes`: Roslyn IDE `CodeFixProvider`s for `FE0001` (`MustUseCodeFixProvider` inserting explicit `_ = ...` discards) and `FE0301` (`TypestateCodeFixProvider` adding `[ConsumesSelf]`), packaged in a dedicated assembly per Roslyn `RS1038`.
- `BenchmarkDotNet` suite (`benchmarks/Ferrous.Benchmarks`) verifying zero-allocation guarantees for `ScopeGuard<TState>`, `Result<T, TError>`, and `[DiscriminatedUnion]`.
- Transitive `Ferrous` metapackage smoke test in CI validating that `Ferrous.Unions` and `FE0001`/`FE0200`/`FE0300` activate transitively from a single `PackageReference`.

### Fixed
- Removed `ReferenceOutputAssembly="false"` from analyzer/generator `ProjectReference`s in `Ferrous.csproj` so NuGet Pack includes all analyzer, generator, and code-fix packages in `Ferrous.nuspec` with `include="All"`.

### Changed
- Upgraded all `FE*` Roslyn diagnostics (`Ferrous.Annotations`, `Ferrous.Unions`, `Ferrous.Ownership`, `Ferrous.States`) to `rustc`-style messages with `note:` / `help:` hints, clickable Wiki `helpLinkUri`s, and move-site `AdditionalLocations` in `Ferrous.Ownership` (`FE0200` / `FE0201`).
- Enabled compile-time analyzer dogfooding across `Ferrous.Guard`, `Ferrous.Results`, and all test projects, and documented diagnostic and dogfooding standards in `AGENTS.md`.

## [1.0.1] - 2026-11-29

### Changed
- Added CI, NuGet, `.NET 10.0 | 11.0`, and MIT License badges to the root `README.md` (included in the `Ferrous` metapackage on NuGet.org).
- Expanded `ROADMAP.md` with `Ferrous.Tool` (`dotnet fe` CLI) and the Clippy-style pedantic analyzer suite (`Ferrous.Pedantic`, `FE0400`–`FE0404`).

## [1.0.0] - 2026-11-29

### Added
- **Phase 3: Ownership & Typestates (Static Analysis):**
  - `Ferrous.Core`: added `[Typestate(IsInitial = ...)]` attribute.
  - `Ferrous.Ownership`: CFG-based Roslyn diagnostic analyzer enforcing Rust-style affine move semantics (`FE0200` definite use-after-move, `FE0201` possible use-after-move across branches and loops, reassignment revival, and closure capture checks).
  - `Ferrous.States`: Roslyn diagnostic analyzer enforcing linear typestate protocols (`FE0300` non-initial direct construction, `FE0301` transition missing `[ConsumesSelf]`, `FE0302` discarded transition result).
  - Wired `Ferrous.Ownership` and `Ferrous.States` into the `Ferrous` metapackage with transitive analyzer flow.
- Dedicated per-package NuGet `README.md` files for all `Ferrous.*` packages (with the `Ferrous` metapackage falling back to the root `README.md`).
- Wiki documentation for Ownership and Typestate protocols, and reworked `ROADMAP.md` into a Now / Next / Later roadmap.

## [0.2.0] - 2026-11-29

### Added
- **Phase 2: Expressive Syntax (Source Generators & Validation):**
  - `Ferrous.Annotations`: Roslyn diagnostic analyzer (`FE0001`) enforcing `[MustUse]` on methods, constructors, types (including `Result<T, TError>`, `Option<T>`, `ScopeGuard`), and awaited `Task<T>` / `ValueTask<T>` return values, while respecting explicit `_ = ...` discards.
  - `Ferrous.Unions`: `IIncrementalGenerator` for `[DiscriminatedUnion]` partial structs generating zero-boxing tagged unions with `Kind` enum, `Is*`, `TryGet*`, exhaustive `Match`, structural equality, `FE0100` validation diagnostics, and automatic `.NET 11+` / C# 15 `[Union]` protocol light-up (`<Variant>Case` structs, creation constructors, `HasValue`, `TryGetValue`, `Value`).
  - Wired `Ferrous.Annotations` and `Ferrous.Unions` into the `Ferrous` metapackage with transitive analyzer flow.

## [0.1.0] - 2026-11-29

### Added
- Initial Phase 1 foundation:
  - `Ferrous.Core`: shared attributes (`[MustUse]`, `[DiscriminatedUnion]`, `[Consuming]`, `[ConsumesSelf]`).
  - `Ferrous.Guard`: stack-allocated `ref struct` scope guards (`ScopeGuard`, `ScopeGuard<TState>`) with `Defer`, `Dismiss`, and idempotent `Dispose`.
  - `Ferrous.Results`: allocation-free `readonly struct` `Result<T, TError>` (with uninitialized `default` protection) and `Option<T>` with full combinator suites.
  - `Ferrous`: top-level NuGet metapackage bundling all `Ferrous.*` packages.
- Multi-targeting for `net10.0` and `net11.0` (plus `netstandard2.0` for `Ferrous.Core`), NativeAOT/trimming compatibility, strict `.editorconfig`, CI with 90% coverage floor, Wiki auto-publishing, and NuGet OIDC Trusted Publishing release workflow.

[Unreleased]: https://github.com/bradwestness/Ferrous/compare/v3.9.0...HEAD
[3.9.0]: https://github.com/bradwestness/Ferrous/compare/v3.8.5...v3.9.0
[1.2.0]: https://github.com/bradwestness/Ferrous/compare/v1.1.1...v1.2.0
[1.1.1]: https://github.com/bradwestness/Ferrous/compare/v1.1.0...v1.1.1
[1.1.0]: https://github.com/bradwestness/Ferrous/compare/v1.0.2...v1.1.0
[1.0.2]: https://github.com/bradwestness/Ferrous/compare/v1.0.1...v1.0.2
[1.0.1]: https://github.com/bradwestness/Ferrous/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/bradwestness/Ferrous/compare/v0.2.0...v1.0.0
[0.2.0]: https://github.com/bradwestness/Ferrous/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/bradwestness/Ferrous/releases/tag/v0.1.0
