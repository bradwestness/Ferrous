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
