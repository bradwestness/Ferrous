using Ferrous.Concurrency.Analyzers;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Pedantic.Tests;

/// <summary>
/// Exact-span (<c>[|...|]</c>) and false-positive edge-case tests verifying that new v2.5/v2.6
/// analyzers pinpoint exact spans and stay silent on valid C# idioms.
/// </summary>
public sealed class ExactSpanAndFalsePositiveTests
{
    [Fact]
    public void DivisionSafety_ExactSpans_AndPatternGuardsStayClean()
    {
        const string marked = """
            using Ferrous;

            public static class Demo
            {
                [NoThrow]
                public static int Mixed(int a, int b)
                {
                    int bad = [|a / b|];
                    int safePatternNotZero = b is not 0 ? a / b : 0;
                    int safePatternGtZero = b is > 0 ? a % b : 0;
                    if (b is 0)
                    {
                        return bad + safePatternNotZero + safePatternGtZero;
                    }

                    return a / b;
                }
            }
            """;

        CompileAssert.VerifySpans(marked, DivisionSafetyAnalyzer.DiagnosticId);
    }

    [Fact]
    public void OwnedDisposableField_ExactSpan_InjectedFieldsStayClean()
    {
        const string marked = """
            using System;
            using System.IO;

            public sealed class InjectedService
            {
                private readonly MemoryStream _injected;
                public InjectedService(MemoryStream injected) => _injected = injected;
                public long Len => _injected.Length;
            }

            public sealed class ProperlyDisposedOwner : IDisposable
            {
                private readonly MemoryStream _owned = new();
                public void Dispose() => _owned.Dispose();
            }

            public sealed class LeakyOwner
            {
                private readonly MemoryStream [|_leaked|] = new();
                public long Len => _leaked.Length;
            }
            """;

        CompileAssert.VerifySpans(marked, OwnedDisposableFieldAnalyzer.DiagnosticId);
    }

    [Fact]
    public void EqualityAndHash_ExactSpans_ReadOnlyRecordStructAndExplicitComparerStayClean()
    {
        const string marked = """
            using System;
            using System.Collections.Generic;

            public readonly record struct GoodKey(int Id);
            public struct PlainKey { public int Id; }

            public sealed class KeyHolder
            {
                private readonly int _safe = 1;
                public int Mutable { get; set; }
                public override int GetHashCode() => HashCode.Combine(_safe, [|Mutable|]);
            }
            """;

        CompileAssert.VerifySpans(marked, EqualityAndHashAnalyzer.MutableHashKeyDiagnosticId);
        // Strip only FE0437 marker in a separate clean check:
        const string markedStructKey = """
            using System.Collections.Generic;

            public readonly record struct GoodKey(int Id);
            public struct PlainKey { public int Id; }

            public static class Demo
            {
                public static void Build(IEqualityComparer<PlainKey> comparer)
                {
                    _ = new Dictionary<GoodKey, int>();
                    _ = new Dictionary<PlainKey, int>(comparer);
                    _ = [|new Dictionary<PlainKey, int>()|];
                }
            }
            """;
        CompileAssert.VerifySpans(markedStructKey, EqualityAndHashAnalyzer.StructHashBoxingDiagnosticId);
    }

    [Fact]
    public void UncheckedEnumCast_ExactSpan_FlagsAndConstantsStayClean()
    {
        const string marked = """
            using System;

            public enum Mode { Fast = 1, Safe = 2 }
            [Flags] public enum Bits { None = 0, A = 1, B = 2 }

            public static class Demo
            {
                public static Mode Run(int raw)
                {
                    _ = (Mode)1;
                    _ = (Bits)raw;
                    return [|(Mode)raw|];
                }
            }
            """;

        CompileAssert.VerifySpans(marked, UncheckedEnumCastAnalyzer.DiagnosticId);
    }

    [Fact]
    public void LockAcrossAwait_ExactSpans_AllowsSemaphoreSlimAndAsyncLease_FlagsSyncLocks()
    {
        const string marked = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class GateWorker
            {
                private readonly SemaphoreSlim _gate = new(1, 1);
                private readonly ReaderWriterLockSlim _rw = new();
                private readonly object _mon = new();

                public async Task SafeSemaphoreGateAsync()
                {
                    await _gate.WaitAsync();
                    try
                    {
                        await Task.Delay(1);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }

                public async Task SafeAsyncLeaseAsync()
                {
                    using (await EnterMutationAsync())
                    {
                        await Task.Delay(1);
                    }
                }

                public async Task UnsafeMonitorAcrossAwaitAsync()
                {
                    Monitor.Enter(_mon);
                    try
                    {
                        [|await Task.Yield()|];
                    }
                    finally
                    {
                        Monitor.Exit(_mon);
                    }
                }

                public async Task UnsafeSyncLeaseAcrossAwaitAsync()
                {
                    using (EnterReadLock())
                    {
                        [|await Task.Yield()|];
                    }

                    await Task.Yield();
                }

                private async Task<IDisposable> EnterMutationAsync()
                {
                    await _gate.WaitAsync();
                    return new AsyncLease(_gate);
                }

                private IDisposable EnterReadLock()
                {
                    _rw.EnterReadLock();
                    return new SyncLease(_rw);
                }

                private sealed class AsyncLease(SemaphoreSlim gate) : IDisposable
                {
                    public void Dispose() => gate.Release();
                }

                private sealed class SyncLease(ReaderWriterLockSlim rw) : IDisposable
                {
                    public void Dispose() => rw.ExitReadLock();
                }
            }
            """;

        CompileAssert.VerifySpans(marked, LockAcrossAwaitAnalyzer.LockHeldAcrossAwaitDiagnosticId);
    }

    [Fact]
    public void UnawaitedTask_ExactSpans_AllowsObservedAndStoredTasks_FlagsBareFireAndForget()
    {
        const string marked = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;

            public sealed class BackgroundCoordinator
            {
                private Task<int>? _inflight;
                private readonly List<Task> _tracked = new();

                public void Run()
                {
                    StartTrackedRefresh();
                    StartWithContinuation();
                    StartWithObservedHelper();
                    StartInCollection();
                    UnobservedAsync().ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

                    [|Task.Run(() => 42);|]
                    [|UnobservedAsync();|]
                }

                private Task<int> StartTrackedRefresh()
                {
                    var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _inflight = tcs.Task;
                    _ = Task.Run(() => tcs.TrySetResult(1));
                    return tcs.Task;
                }

                private Task StartWithContinuation()
                {
                    Task work = Task.Run(() => 1);
                    _ = work.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return work;
                }

                private Task StartWithObservedHelper()
                {
                    return Observed(Task.Run(() => 1));
                }

                private Task StartInCollection()
                {
                    Task work = Task.Run(() => 1);
                    _tracked.Add(work);
                    return work;
                }

                private static Task Observed(Task task)
                {
                    _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return task;
                }

                private static async Task UnobservedAsync() => await Task.Yield();
            }
            """;

        CompileAssert.VerifySpans(marked, PedanticAnalyzer.UnawaitedTaskDiagnosticId);
    }

    [Fact]
    public void CollectionMutation_ExactSpans_AllowsHashSetAndDictionaryRemove_FlagsListQueueStackSortedSetAndAdd()
    {
        const string marked = """
            using System.Collections.Concurrent;
            using System.Collections.Generic;

            public static class CollectionDemo
            {
                public static void SafeRemovals(
                    HashSet<int> set,
                    Dictionary<string, int> dict,
                    ConcurrentDictionary<string, int> concurrent)
                {
                    foreach (int item in set)
                    {
                        if (item == 0)
                        {
                            set.Remove(item);
                        }
                    }

                    foreach (KeyValuePair<string, int> kv in dict)
                    {
                        if (kv.Value == 0)
                        {
                            dict.Remove(kv.Key);
                        }
                    }

                    foreach (KeyValuePair<string, int> kv in concurrent)
                    {
                        concurrent.TryAdd("k", 1);
                    }
                }

                public static void UnsafeMutations(
                    List<int> list,
                    Queue<int> queue,
                    Stack<int> stack,
                    SortedSet<int> sorted,
                    HashSet<int> set,
                    Dictionary<string, int> dict)
                {
                    foreach (int item in list)
                    {
                        [|list.Remove(item)|];
                    }

                    foreach (int item in queue)
                    {
                        [|queue.Enqueue(item)|];
                    }

                    foreach (int item in stack)
                    {
                        [|stack.Push(item)|];
                    }

                    foreach (int item in sorted)
                    {
                        [|sorted.Remove(item)|];
                    }

                    foreach (int item in set)
                    {
                        [|set.Add(item + 1)|];
                    }

                    foreach (KeyValuePair<string, int> kv in dict)
                    {
                        [|dict.Add(kv.Key + "2", kv.Value)|];
                    }
                }
            }
            """;

        CompileAssert.VerifySpans(marked, FerrousDiagnostics.CollectionMutatedWhileBorrowed);
    }

    [Fact]
    public void UncancellableAsyncLoop_ExactSpans_AllowsForwardedAndLinkedToken_FlagsNoneAndIgnored()
    {
        const string marked = """
            using System.Threading;
            using System.Threading.Tasks;

            public static class LoopWorker
            {
                public static async Task SafeDirectAwaitToken(CancellationToken ct)
                {
                    while (true)
                    {
                        await Task.Delay(10, ct);
                    }
                }

                public static async Task SafeLinkedToken(CancellationToken ct)
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    CancellationToken token = linked.Token;
                    while (true)
                    {
                        await Task.Delay(10, token);
                    }
                }

                public static async Task UnsafeNoneToken(CancellationToken ct)
                {
                    [|while (true)
                    {
                        await Task.Delay(10, CancellationToken.None);
                    }|]
                }

                public static async Task UnsafeIgnoredToken(CancellationToken ct)
                {
                    [|while (true)
                    {
                        await Task.Yield();
                    }|]
                }
            }
            """;

        CompileAssert.VerifySpans(marked, UncancellableAsyncLoopAnalyzer.DiagnosticId);
    }

    [Fact]
    public void UncheckedEnumCast_ExactSpans_AllowsPrivateFieldExclusivelyWrittenFromEnum()
    {
        const string marked = """
            using System.Threading;

            public enum CircuitState { Closed = 0, Open = 1, HalfOpen = 2 }

            public sealed class StateMachine
            {
                private int _state = (int)CircuitState.Closed;
                private int _dirty = (int)CircuitState.Closed;

                public CircuitState Current => (CircuitState)Volatile.Read(ref _state);

                public CircuitState DirectRead => (CircuitState)_state;

                public void Trip() => Interlocked.Exchange(ref _state, (int)CircuitState.Open);

                public bool TryClose() =>
                    Interlocked.CompareExchange(ref _state, (int)CircuitState.Closed, (int)CircuitState.HalfOpen) == (int)CircuitState.HalfOpen;

                public CircuitState ReadDirty(int arbitrary)
                {
                    _dirty = arbitrary;
                    return [|(CircuitState)_dirty|];
                }
            }
            """;

        CompileAssert.VerifySpans(marked, UncheckedEnumCastAnalyzer.DiagnosticId);
    }

    [Fact]
    public void OwnedDisposableField_ExactSpans_HonoursCA2213AndS2930SuppressMessage()
    {
        const string marked = """
            using System.Diagnostics.CodeAnalysis;
            using System.IO;

            public sealed class SuppressedFieldOwner
            {
                [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Managed externally")]
                private readonly MemoryStream _suppressedField = new();

                public long Len => _suppressedField.Length;
            }

            [SuppressMessage("Major Code Smell", "S2930:IDisposables should be disposed", Justification = "Lifetime managed by host")]
            public sealed class SuppressedTypeOwner
            {
                private readonly MemoryStream _suppressedByType = new();

                public long Len => _suppressedByType.Length;
            }

            public sealed class UnsuppressedOwner
            {
                private readonly MemoryStream [|_leaked|] = new();

                public long Len => _leaked.Length;
            }
            """;

        CompileAssert.VerifySpans(marked, OwnedDisposableFieldAnalyzer.DiagnosticId);
    }

    [Fact]
    public void UnawaitedTask_ExactSpans_AllowsAwaitedTaskWhenAny_StillFlagsUnwrappedNestedTask()
    {
        const string marked = """
            using System.Threading.Tasks;

            public static class TimeoutHelpers
            {
                public static async Task SafeWhenAny(Task work, Task delay)
                {
                    await Task.WhenAny(work, delay);
                    await Task.WhenAny(work, delay).ConfigureAwait(false);
                }

                public static async Task UnsafeStartNewAsync()
                {
                    [|await Task.Factory.StartNew(async () => await Task.Delay(1));|]
                }

                public static void UnsafeBareCall()
                {
                    [|Task.Delay(1);|]
                }
            }
            """;

        CompileAssert.VerifySpans(marked, FerrousDiagnostics.UnawaitedTask);
    }

    [Fact]
    public void ArrayPoolSafety_ExactSpans_AllowsMemoryMarshalGetReference_StillFlagsUnslicedSpan()
    {
        const string marked = """
            using System;
            using System.Buffers;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;

            public static class PoolCopyHelpers
            {
                public static void SafeCopyViaGetReference(byte[] src, int written)
                {
                    byte[] dst = ArrayPool<byte>.Shared.Rent(written * 2);
                    Span<byte> dstSpan = dst.AsSpan();
                    Unsafe.CopyBlockUnaligned(
                        ref MemoryMarshal.GetReference(dstSpan),
                        ref MemoryMarshal.GetReference(src.AsSpan()),
                        (uint)written);
                    ref byte directRef = ref MemoryMarshal.GetReference(dst.AsSpan());
                    _ = directRef;
                    ArrayPool<byte>.Shared.Return(dst);
                }

                public static int UnsafeUnslicedSpan(int requested)
                {
                    byte[] buf = ArrayPool<byte>.Shared.Rent(requested);
                    Span<byte> bad = [|buf.AsSpan()|];
                    int len = bad.Length;
                    ArrayPool<byte>.Shared.Return(buf);
                    return len;
                }
            }
            """;

        CompileAssert.VerifySpans(marked, ArrayPoolSafetyAnalyzer.DiagnosticId);
    }
}
