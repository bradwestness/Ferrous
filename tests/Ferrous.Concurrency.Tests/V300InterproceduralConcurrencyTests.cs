using System.Collections.Immutable;
using Ferrous.Concurrency.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class V300InterproceduralConcurrencyTests
{
    [Fact]
    public async Task LockOrderDeadlock_CrossMethodHelperCycle_ReportsFE0505()
    {
        const string code = """
            public sealed class Bank
            {
                private readonly object _a = new();
                private readonly object _b = new();

                public void TransferAB()
                {
                    lock (_a)
                    {
                        LockBHelper();
                    }
                }

                public void TransferBA()
                {
                    lock (_b)
                    {
                        LockAHelper();
                    }
                }

                private void LockBHelper()
                {
                    lock (_b) { }
                }

                private void LockAHelper()
                {
                    lock (_a) { }
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(code, new LockOrderDeadlockAnalyzer());
        Assert.Contains(diags, d => d.Id == FerrousDiagnostics.LockOrderDeadlock);
    }

    [Fact]
    public async Task LockOrderDeadlock_ConsistentCrossMethodOrder_IsClean()
    {
        const string code = """
            public sealed class Bank
            {
                private readonly object _a = new();
                private readonly object _b = new();

                public void First()
                {
                    lock (_a)
                    {
                        LockBHelper();
                    }
                }

                public void Second()
                {
                    lock (_a)
                    {
                        lock (_b) { }
                    }
                }

                private void LockBHelper()
                {
                    lock (_b) { }
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(code, new LockOrderDeadlockAnalyzer());
        Assert.DoesNotContain(diags, d => d.Id == FerrousDiagnostics.LockOrderDeadlock);
    }

    [Fact]
    public async Task LockAcrossAwait_HelperAcquireAndHelperRelease_TrackedInterprocedurally()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class Worker
            {
                private readonly ReaderWriterLockSlim _rw = new();

                private void Acquire() => _rw.EnterWriteLock();
                private void Release() => _rw.ExitWriteLock();

                public async Task BadAsync()
                {
                    Acquire();
                    await Task.Delay(1);
                    Release();
                }

                public async Task GoodAsync()
                {
                    Acquire();
                    Release();
                    await Task.Delay(1);
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(code, new LockAcrossAwaitAnalyzer());
        Assert.Single(diags, d => d.Id == FerrousDiagnostics.LockHeldAcrossAwait);
    }

    [Fact]
    public async Task ValueTaskSafety_DirectAnalyzer_CoversDoubleAwaitFieldAndBlockingResult()
    {
        const string code = """
            using System.Threading.Tasks;

            public sealed class Holder
            {
                private ValueTask<int> _stored;
                public ValueTask StoredProp { get; set; }

                public async Task BadReuseAsync()
                {
                    ValueTask<int> vt = GetAsync();
                    int a = await vt;
                    int b = await vt;
                    _ = a + b;

                    ValueTask vt2 = DoAsync();
                    Task t = vt2.AsTask();
                    await vt2;
                    await t;
                }

                public int BadBlockingResult()
                {
                    ValueTask<int> vt = GetAsync();
                    int x = vt.Result;
                    int y = GetAsync().GetAwaiter().GetResult();
                    return x + y;
                }

                public async Task<int> GoodSingleAwaitAsync()
                {
                    ValueTask<int> vt = GetAsync();
                    if (vt.IsCompletedSuccessfully)
                    {
                        return vt.Result;
                    }

                    return await vt;
                }

                private static ValueTask<int> GetAsync() => ValueTask.FromResult(1);
                private static ValueTask DoAsync() => ValueTask.CompletedTask;
            }
            """;

        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(code, new ValueTaskSafetyAnalyzer());
        Assert.True(diags.Count(d => d.Id == FerrousDiagnostics.ValueTaskSafetyViolation) >= 5);
    }

    [Fact]
    public async Task UncancellableAsyncLoop_DirectAnalyzer_FlagsInfiniteLoopIgnoringToken()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class Poller
            {
                public async Task BadWhileTrue(CancellationToken ct)
                {
                    while (true)
                    {
                        await Task.Delay(10);
                    }
                }

                public async Task BadForEver(CancellationToken ct)
                {
                    for (;;)
                    {
                        await Task.Delay(10);
                    }
                }

                public async Task GoodLoop(CancellationToken ct)
                {
                    while (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(10, ct);
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(code, new UncancellableAsyncLoopAnalyzer());
        Assert.Equal(2, diags.Count(d => d.Id == FerrousDiagnostics.UncancellableAsyncLoop));
    }

    [Fact]
    public async Task LockOrderDeadlock_UsingAndUsingDeclarationWithMutex_ReportsFE0505()
    {
        const string code = """
            using Ferrous.Concurrency;

            public sealed class AccountPair
            {
                private readonly Mutex<int> _m1 = new(1);
                private readonly Mutex<int> _m2 = new(2);

                public void Order12()
                {
                    using var g1 = _m1.Lock();
                    using var g2 = _m2.Lock();
                    g1.Value += g2.Value;
                }

                public void Order21()
                {
                    using (_m2.Lock())
                    {
                        using (_m1.Lock())
                        {
                        }
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(code, new LockOrderDeadlockAnalyzer());
        Assert.Contains(diags, d => d.Id == FerrousDiagnostics.LockOrderDeadlock);
    }

    [Fact]
    public async Task ValueTaskSafety_BranchingAndConfigureAwait_CoversAdditionalCfgPaths()
    {
        const string code = """
            using System.Threading.Tasks;

            public sealed class BranchDemo
            {
                public async Task<int> BranchReuseAsync(bool flag)
                {
                    ValueTask<int> vt = GetAsync();
                    if (flag)
                    {
                        _ = await vt.ConfigureAwait(false);
                    }

                    return await vt;
                }

                public async Task<int> ReassignedIsCleanAsync(bool flag)
                {
                    ValueTask<int> vt = GetAsync();
                    int a = await vt;
                    vt = GetAsync();
                    int b = await vt;
                    return a + b;
                }

                private static ValueTask<int> GetAsync() => ValueTask.FromResult(1);
            }
            """;

        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(code, new ValueTaskSafetyAnalyzer());
        Assert.Single(diags, d => d.Id == FerrousDiagnostics.ValueTaskSafetyViolation);
    }

    [Fact]
    public async Task ValueTask_PreserveGetAwaiterGetResult_DoesNotReportFE0507()
    {
        const string code = """
            using System.Threading.Tasks;

            public static class ValueTaskPreserveHelper
            {
                public static int SyncWait(ValueTask<int> task)
                {
                    if (task.IsCompleted)
                    {
                        return task.Result;
                    }

                    return task.Preserve().GetAwaiter().GetResult();
                }

                public static ValueTask<int> EarlyReturnGuard(ValueTask<int> task)
                {
                    if (!task.IsCompletedSuccessfully)
                    {
                        return AwaitAsync(task);
                    }

                    int value = task.Result;
                    return ValueTask.FromResult(value + 1);
                }

                private static async ValueTask<int> AwaitAsync(ValueTask<int> task) => (await task) + 1;

                public static async Task<int> ForEachTupleDeconstruction(System.Collections.Generic.List<(int Id, ValueTask<int> Task)> items)
                {
                    int sum = 0;
                    foreach (var (id, task) in items)
                    {
                        sum += id + await task;
                    }

                    return sum;
                }

                public static ValueTask<int> ElseBranchCompletedGuard(ValueTask<int> task)
                {
                    if (!task.IsCompletedSuccessfully)
                    {
                        return AwaitAsync(task);
                    }
                    else
                    {
                        return ValueTask.FromResult(task.GetAwaiter().GetResult());
                    }
                }

                public static async Task<int> OutVarInLoop(int count)
                {
                    int sum = 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (TryBegin(i, out ValueTask<int> vt))
                        {
                            sum += await vt;
                        }
                    }

                    return sum;
                }

                private static bool TryBegin(int value, out ValueTask<int> vt)
                {
                    vt = ValueTask.FromResult(value);
                    return true;
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(code, new ValueTaskSafetyAnalyzer());
        Assert.DoesNotContain(diags, d => d.Id == FerrousDiagnostics.ValueTaskSafetyViolation);
    }

    [Fact]
    public async Task LockOrderDeadlock_RwLockAndThreadingLock_CoversAdditionalLockTypes()
    {
        const string code = """
            using System.Threading;
            using Ferrous.Concurrency;

            public sealed class MultiLock
            {
                private readonly RwLock<int> _rw = new(1);
                private readonly Lock _sysLock = new();

                public void Order1()
                {
                    using var r = _rw.Read();
                    using var s = _sysLock.EnterScope();
                    _ = r.Value;
                }

                public void Order2()
                {
                    using (_sysLock.EnterScope())
                    {
                        using var w = _rw.Write();
                        w.Value = 2;
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(code, new LockOrderDeadlockAnalyzer());
        Assert.Contains(diags, d => d.Id == FerrousDiagnostics.LockOrderDeadlock);
    }

    [Fact]
    public async Task LockOrderDeadlock_AsyncMutexAndAsyncRwLock_AndCancellationPropagation()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;
            using Ferrous.Concurrency;

            public sealed class AsyncMultiLock
            {
                private readonly AsyncMutex<int> _m = new(1);
                private readonly AsyncRwLock<int> _rw = new(2);

                public async Task Order1(CancellationToken ct)
                {
                    using var g = await _m.LockAsync(ct);
                    using var r = await _rw.ReadAsync(ct);
                    await Task.Delay(1);
                    _ = g.Value + r.Value;
                }

                public async Task Order2(CancellationToken ct)
                {
                    using var w = await _rw.WriteAsync(ct);
                    using var g = await _m.LockAsync(ct);
                    w.Value = g.Value;
                }
            }
            """;

        ImmutableArray<Diagnostic> deadlockDiags = await AnalyzeAsync(code, new LockOrderDeadlockAnalyzer());
        Assert.Contains(deadlockDiags, d => d.Id == FerrousDiagnostics.LockOrderDeadlock);

        ImmutableArray<Diagnostic> cancelDiags = await AnalyzeAsync(code, new CancellationPropagationAnalyzer());
        Assert.Contains(cancelDiags, d => d.Id == FerrousDiagnostics.MissingCancellationPropagation);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, DiagnosticAnalyzer analyzer)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        var refs = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
            .ToList();

        CSharpCompilation compilation = CSharpCompilation.Create(
            "V300InterproceduralConcurrencyTests",
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([analyzer]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
