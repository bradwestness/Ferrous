using System.Collections.Immutable;
using System.Globalization;
using Ferrous.Concurrency.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class ConcurrencyAnalyzerTests
{
    [Fact]
    public async Task ThreadConfinedAttribute_CapturedInTaskRun_ReportsFE0500()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;
            using Ferrous;

            [ThreadConfined]
            public interface IUiService { }

            public sealed class UiServiceImpl : IUiService { }

            [ThreadConfined]
            public sealed class UiContext { }

            public static class Demo
            {
                public static void Run(UiContext ctx, UiServiceImpl svc)
                {
                    _ = Task.Run(() => _ = ctx.ToString());
                    Parallel.Invoke(() => _ = svc.ToString());
                    ThreadPool.QueueUserWorkItem(static s => _ = s, "safe-string");
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0500 = diagnostics.Where(d => d.Id == FerrousDiagnostics.ThreadConfinedCapture).ToArray();
        Assert.Equal(2, fe0500.Length);
        string msg = fe0500[0].GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("ctx", msg, StringComparison.Ordinal);
        Assert.Contains("Task.Run", msg, StringComparison.Ordinal);
        Assert.Contains("help:", msg, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThreadUnsafeCollections_CapturedAcrossParallelOrThreadOrThreadPool_ReportsFE0500()
    {
        const string code = """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;

            public static class Demo
            {
                public static void Run()
                {
                    var list = new List<int>();
                    Parallel.For(0, 10, i => list.Add(i));

                    var dict = new Dictionary<string, int>();
                    _ = new Thread(() => dict["a"] = 1);

                    ThreadPool.QueueUserWorkItem(static s => _ = s, list);
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Equal(3, diagnostics.Count(d => d.Id == FerrousDiagnostics.ThreadConfinedCapture));
    }

    [Fact]
    public async Task ThreadSafeTypes_CapturedInTaskRun_ReportsNoDiagnostics()
    {
        const string code = """
            using System.Collections.Concurrent;
            using System.Threading.Tasks;
            using Ferrous.Concurrency;

            public static class Demo
            {
                public static Task Run()
                {
                    var mutex = new Mutex<int>(0);
                    var bag = new ConcurrentBag<int>();
                    return Task.Run(() =>
                    {
                        using var guard = mutex.Lock();
                        guard.Value++;
                        bag.Add(guard.Value);
                    });
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.DoesNotContain(diagnostics, d => d.Id == FerrousDiagnostics.ThreadConfinedCapture);
    }

    [Fact]
    public async Task SynchronizedThisCapture_AndReadOnlyParallelDictionary_DoNotReportFE0500()
    {
        const string code = """
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Ferrous;

            public sealed class SynchronizedService
            {
                private readonly Dictionary<string, Task> _running = new();
                private readonly Lock _gate = new();

                public void Start()
                {
                    lock (_gate)
                    {
                        _running["a"] = Task.Run(() => this.Work());
                    }
                }

                private void Work()
                {
                    lock (_gate)
                    {
                        _running.Clear();
                    }
                }
            }

            [ThreadConfined]
            public sealed class ConfinedService
            {
                public void Start() => _ = Task.Run(() => this.Work());
                private void Work() { }
            }

            public static class ParallelReader
            {
                public static void ReadOnlyParallel(string[] keys)
                {
                    var expected = keys.ToDictionary(k => k, k => k.Length);
                    Parallel.For(0, 100, i => { _ = expected[keys[i % keys.Length]]; });
                }

                public static void MutatingAfterCapture(string[] keys)
                {
                    var map = keys.ToDictionary(k => k, k => k.Length);
                    _ = Task.Run(() => _ = map["a"]);
                    map["b"] = 2;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0500 = diagnostics.Where(d => d.Id == FerrousDiagnostics.ThreadConfinedCapture).ToArray();
        Assert.Equal(2, fe0500.Length);
        Assert.Contains(fe0500, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("ConfinedService", StringComparison.Ordinal));
        Assert.Contains(fe0500, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("map", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InterlockedPrivateStatic_AndReadOnlyPrivateLookupTables_DoNotReportFE0501()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Threading;

            public static class StaticPatterns
            {
                private static long _version;
                private static readonly string[] Names = ["a", "b"];
                private static readonly HashSet<string> Words = new(StringComparer.Ordinal) { "x" };
                [ThreadStatic] private static int _tlsCounter;

                // Still unsafe: mutated or escaped or public
                private static readonly List<string> MutatedList = new();
                private static readonly string[] EscapedArray = ["c"];
                private static int _unguardedCounter;
                public static readonly string[] PublicTable = ["d"];

                public static long NextVersion() => Interlocked.Increment(ref _version);
                public static string GetName(int i) => Names[i % Names.Length];
                public static bool HasWord(string w) => Words.Contains(w);
                public static int BumpTls() => ++_tlsCounter;

                public static void Mutate() => MutatedList.Add("bad");
                public static string[] Escape() => EscapedArray;
                public static int BumpUnguarded() => ++_unguardedCounter;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0501 = diagnostics.Where(d => d.Id == FerrousDiagnostics.MutableStaticState).ToArray();
        Assert.Equal(4, fe0501.Length);
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("MutatedList", StringComparison.Ordinal));
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("EscapedArray", StringComparison.Ordinal));
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("_unguardedCounter", StringComparison.Ordinal));
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("PublicTable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AuditRegressions_AsSpanMutation_ConditionalAccess_GenericStatic_RefElement_LoopMutation()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;

            internal static class GenericCache<T>
            {
                internal static int Counter;
            }

            public static class AuditCases
            {
                private static readonly int[] _spanMutated = new int[4];
                private static readonly List<int>? _condMutated = new();
                private static readonly int[] _refAliased = new int[4];

                public static void TriggerStatics()
                {
                    Interlocked.Increment(ref GenericCache<int>.Counter); // clean!
                    _spanMutated.AsSpan()[0] = 42;                        // FE0501
                    _condMutated?.Add(1);                                 // FE0501
                    ref int slot = ref _refAliased[0];                    // FE0501
                    slot = 99;
                }

                public static void TriggerLambdaRaces()
                {
                    var list = new List<int>();
                    for (int i = 0; i < 3; i++)
                    {
                        list.Add(i);
                        _ = Task.Run(() => _ = list.Count);               // FE0500 (loop-carried mutation)
                    }

                    List<int>? maybeList = new();
                    _ = Task.Run(() => maybeList?.Add(1));                // FE0500 (conditional access mutation)
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0501 = diagnostics.Where(d => d.Id == FerrousDiagnostics.MutableStaticState).ToArray();
        Assert.Equal(3, fe0501.Length);
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("_spanMutated", StringComparison.Ordinal));
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("_condMutated", StringComparison.Ordinal));
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("_refAliased", StringComparison.Ordinal));
        Assert.DoesNotContain(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("Counter", StringComparison.Ordinal));

        Diagnostic[] fe0500 = diagnostics.Where(d => d.Id == FerrousDiagnostics.ThreadConfinedCapture).ToArray();
        Assert.Equal(2, fe0500.Length);
    }

    [Fact]
    public async Task CoverageHardening_ReadOnlyStaticHelpers_VolatileRef_StructMemberWrite_AndOuterBlockMutation()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Ferrous;

            public struct MutableCounter { public int Value; }

            [ThreadConfined]
            public sealed class ConfinedDep { }

            public sealed class SyncedWithConfinedField
            {
                private readonly Lock _gate = new();
                private readonly ConfinedDep _dep = new();
                public int Read() { lock (_gate) { return _dep.GetHashCode(); } }
            }

            public static class CoverageCases
            {
                private sealed class PrivateNested
                {
                    public static readonly string[] Table = ["a", "b"];
                }

                private static int _volatileOnly;
                private static int _interlockedTarget;
                private static int _plainReadSource;

                public static int UseReadOnlyTable()
                {
                    int total = 0;
                    foreach (string s in PrivateNested.Table)
                    {
                        total += s.Length;
                    }

                    ReadOnlySpan<string> roSpan = PrivateNested.Table;
                    _ = PrivateNested.Table is not null;
                    _ = string.Join(",", PrivateNested.Table);
                    _ = Array.IndexOf(PrivateNested.Table, "a");
                    _ = PrivateNested.Table.Count();
                    _ = MemoryExtensions.SequenceEqual(roSpan, PrivateNested.Table);
                    _ = Volatile.Read(ref _volatileOnly);
                    _ = Interlocked.Exchange(ref _interlockedTarget, _plainReadSource); // FE0501 on _plainReadSource
                    return total;
                }

                public static void TriggerMoreFE0500(bool cond, SyncedWithConfinedField svc)
                {
                    var counter = new MutableCounter();
                    _ = Task.Run(() => counter.Value = 1); // FE0500: struct field write

                    var list = new List<int>();
                    if (cond)
                    {
                        _ = Task.Run(() => _ = list.Count); // FE0500: mutated in outer block after if
                    }

                    list.Add(42);
                    _ = Task.Run(() => _ = svc.Read()); // FE0500: has [ThreadConfined] field despite Lock
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0501 = diagnostics.Where(d => d.Id == FerrousDiagnostics.MutableStaticState).ToArray();
        Assert.Single(fe0501);
        Assert.Contains("_plainReadSource", fe0501[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        Diagnostic[] fe0500 = diagnostics.Where(d => d.Id == FerrousDiagnostics.ThreadConfinedCapture).ToArray();
        Assert.Equal(3, fe0500.Length);
    }

    [Fact]
    public async Task MutableStaticFields_ReportFE0501_WhileSafeStaticsPass()
    {
        const string code = """
            using System;
            using System.Collections.Concurrent;
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using Ferrous.Concurrency;

            public static class Globals
            {
                public static int Counter;                                         // FE0501
                public static readonly List<int> SharedList = new();               // FE0501
                public static readonly int[] SharedArray = new int[4];             // FE0501

                public const int Constant = 42;                                    // OK
                public static readonly int ReadOnlyInt = 1;                        // OK
                public static readonly Mutex<int> SafeMutex = new(0);              // OK
                public static readonly ConcurrentDictionary<string, int> Map = new(); // OK
                public static readonly ImmutableArray<int> Frozen = ImmutableArray<int>.Empty; // OK
                [ThreadStatic] public static int PerThreadCounter;                 // OK
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0501 = diagnostics.Where(d => d.Id == FerrousDiagnostics.MutableStaticState).ToArray();
        Assert.Equal(3, fe0501.Length);
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("Counter", StringComparison.Ordinal));
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("SharedList", StringComparison.Ordinal));
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("SharedArray", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LockHeldAcrossAwait_ReportsFE0502_OnlyForSynchronousLocks_AllowsSemaphoreSlim()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class Worker
            {
                private readonly SemaphoreSlim _sem = new(1, 1);
                private readonly ReaderWriterLockSlim _rw = new();
                private readonly object _mon = new();
                private readonly Mutex _mutex = new();
                private SpinLock _spin = new();

                public async Task GoodSemaphoreAsync()
                {
                    await _sem.WaitAsync();
                    try
                    {
                        await Task.Delay(1); // OK: SemaphoreSlim is an async gate
                    }
                    finally
                    {
                        _sem.Release();
                    }
                }

                public async Task GoodSemaphoreLeaseAsync()
                {
                    using (await EnterGateAsync())
                    {
                        await Task.Delay(1); // OK: lease releases SemaphoreSlim
                    }
                }

                private async Task<IDisposable> EnterGateAsync()
                {
                    await _sem.WaitAsync();
                    return new SemaphoreLease(_sem);
                }

                private sealed class SemaphoreLease(SemaphoreSlim sem) : IDisposable
                {
                    public void Dispose() => sem.Release();
                }

                public async Task BadSyncLocksAsync()
                {
                    _rw.EnterReadLock();
                    await Task.Yield(); // FE0502
                    _rw.ExitReadLock();

                    Monitor.Enter(_mon);
                    await Task.Yield(); // FE0502
                    Monitor.Exit(_mon);

                    bool taken = false;
                    _spin.Enter(ref taken);
                    await Task.Yield(); // FE0502
                    _spin.Exit();

                    _mutex.WaitOne();
                    await Task.Yield(); // FE0502
                    _mutex.ReleaseMutex();
                }

                public async Task ConditionalSyncLockAsync(bool flag, ReaderWriterLockSlim paramRw)
                {
                    if (flag)
                    {
                        paramRw.EnterWriteLock();
                    }

                    await Task.Yield(); // FE0502 (held on if-branch)
                }

                public void SyncMethod()
                {
                    _rw.EnterReadLock();
                    _rw.ExitReadLock();
                }

                public async Task GoodReleasedInFinallyBeforeAwaitAsync(bool shouldUpdate)
                {
                    if (shouldUpdate)
                    {
                        _rw.EnterWriteLock();
                        try
                        {
                            _ = shouldUpdate;
                        }
                        finally
                        {
                            _rw.ExitWriteLock();
                        }
                    }

                    await Task.Delay(1); // OK (released in finally before await)
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new LockAcrossAwaitAnalyzer());

        Diagnostic[] fe0502 = diagnostics.Where(d => d.Id == LockAcrossAwaitAnalyzer.LockHeldAcrossAwaitDiagnosticId).ToArray();
        Assert.Equal(5, fe0502.Length);
        Assert.All(fe0502, d => Assert.Single(d.AdditionalLocations));
    }

    [Fact]
    public async Task DetachedTaskRunInsideTaskScope_ReportsFE0503()
    {
        const string code = """
            using System.Threading.Tasks;
            using Ferrous.Concurrency;

            public static class ScopeWorker
            {
                public static async Task BadLocalScopeAsync()
                {
                    await using var scope = new TaskScope();
                    _ = Task.Run(() => 1); // FE0503
                    await scope.WaitAllAsync();
                }

                public static Task BadParamScopeAsync(TaskScope scope)
                {
                    _ = Task.Run(() => 2); // FE0503
                    return scope.Spawn(static _ => Task.CompletedTask);
                }

                public static Task GoodOutsideScopeAsync() => Task.Run(() => 3);
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new DetachedTaskAnalyzer());
        Assert.Equal(2, diagnostics.Count(static d => d.Id == DetachedTaskAnalyzer.DetachedTaskInScopeDiagnosticId));
    }

    [Fact]
    public async Task FE0504_AsyncLambdaInsideNonAsyncMethod_DoesNotFalsePositive()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;

            public sealed class DummyRes : IDisposable
            {
                public int Value => 42;
                public void Dispose() { }
            }

            public static class Demo
            {
                private static Task<int> RunHelper(Func<Task<int>> fn) => fn();
                private static Task<int> UseAsync(DummyRes r) => Task.FromResult(r.Value);

                // OK: `using` and `return` are inside an async lambda, not the outer non-async method.
                public static Task<int> GoodTaskRunAsyncLambda()
                {
                    return Task.Run(async () =>
                    {
                        using var res = new DummyRes();
                        return await UseAsync(res);
                    });
                }

                // OK: async lambda passed to helper method.
                public static Task<int> GoodHelperAsyncLambda()
                {
                    return RunHelper(async () =>
                    {
                        using var res = new DummyRes();
                        await Task.Yield();
                        return res.Value;
                    });
                }

                // BAD: non-async method directly returns unawaited Task using disposed resource.
                public static Task<int> BadDirectReturn()
                {
                    using var res = new DummyRes();
                    return UseAsync(res); // FE0504
                }

                // BAD: non-async lambda returning unawaited Task using disposed resource.
                public static Task<int> BadNonAsyncLambda()
                {
                    return RunHelper(() =>
                    {
                        using var res = new DummyRes();
                        return UseAsync(res); // FE0504
                    });
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new DisposedBeforeAwaitAnalyzer());
        Diagnostic[] fe0504 = diagnostics.Where(static d => d.Id == DisposedBeforeAwaitAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(2, fe0504.Length);
    }

    [Fact]
    public async Task FE0505_FreshInstanceReceiver_DoesNotFalsePositive_WhileSameInstanceStillReports()
    {
        const string code = """
            public sealed class Connector
            {
                private readonly object _cancelLock = new();
                private readonly object _cleanupLock = new();
                private static readonly object SharedStaticLock = new();

                public void PerformCancel()
                {
                    lock (_cancelLock)
                    {
                        var fresh = new Connector();
                        fresh.DoCancel(); // distinct instance: must NOT cycle with this._cleanupLock
                    }
                }

                private void DoCancel()
                {
                    lock (_cleanupLock) { }
                }

                public void Break()
                {
                    lock (_cleanupLock)
                    {
                        lock (_cancelLock) { }
                    }
                }

                // Real same-instance cycle:
                private readonly object _a = new();
                private readonly object _b = new();
                public void RealCycle1() { lock (_a) { AcquireB(); } }
                private void AcquireB() { lock (_b) { } }
                public void RealCycle2() { lock (_b) { lock (_a) { } } }

                // Real static-lock cycle through fresh instance:
                private static readonly object _s1 = new();
                public void StaticCycle1()
                {
                    lock (_s1)
                    {
                        var fresh = new Connector();
                        fresh.AcquireSharedStatic();
                    }
                }
                private void AcquireSharedStatic() { lock (SharedStaticLock) { } }
                public void StaticCycle2() { lock (SharedStaticLock) { lock (_s1) { } } }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new LockOrderDeadlockAnalyzer());
        Diagnostic[] fe0505 = diagnostics.Where(static d => d.Id == LockOrderDeadlockAnalyzer.DiagnosticId).ToArray();
        Assert.DoesNotContain(fe0505, d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("_cancelLock", StringComparison.Ordinal));
        Assert.Contains(fe0505, d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("_a", StringComparison.Ordinal));
        Assert.Contains(fe0505, d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("_s1", StringComparison.Ordinal));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, DiagnosticAnalyzer? analyzer = null)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Collections.Concurrent.ConcurrentBag<>).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ImmutableArray<>).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ThreadConfinedAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Mutex<>).Assembly.Location),
        };

        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (string dll in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Threading.dll", "System.Threading.ThreadPool.dll", "System.Threading.Thread.dll", "System.Threading.Tasks.Parallel.dll" })
        {
            string path = Path.Combine(runtimeDir, dll);
            if (File.Exists(path))
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "ConcurrencyAnalyzerTestsAssembly",
            syntaxTrees: [tree],
            references: refs,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([analyzer ?? new ConcurrencyAnalyzer()]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
