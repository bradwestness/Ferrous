using System.Collections.Immutable;
using System.Globalization;
using Ferrous.Concurrency.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class ConcurrencyV26Tests
{
    [Fact]
    public async Task LockOrderDeadlockAnalyzer_DetectsCycleAcrossLockAndMutex_ReportsFE0505()
    {
        const string code = """
            using Ferrous.Concurrency;

            public sealed class Bank
            {
                private readonly object _a = new();
                private readonly object _b = new();
                private readonly Mutex<int> _m1 = new(1);
                private readonly Mutex<int> _m2 = new(2);

                public void LockAB()
                {
                    lock (_a)
                    {
                        lock (_b) { }
                    }
                }

                public void LockBA()
                {
                    lock (_b)
                    {
                        lock (_a) { }
                    }
                }

                public void Mutex12()
                {
                    using var g1 = _m1.Lock();
                    using var g2 = _m2.Lock();
                    _ = g1.Value + g2.Value;
                }

                public void Mutex21()
                {
                    using var g2 = _m2.Lock();
                    using var g1 = _m1.Lock();
                    _ = g1.Value + g2.Value;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new LockOrderDeadlockAnalyzer());

        Diagnostic[] fe0505 = diagnostics.Where(d => d.Id == LockOrderDeadlockAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(2, fe0505.Length);
        foreach (Diagnostic d in fe0505)
        {
            Assert.Single(d.AdditionalLocations);
            Assert.Contains("lock-order cycle", d.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LockOrderDeadlockAnalyzer_ConsistentLockOrder_ReportsNoFE0505()
    {
        const string code = """
            public sealed class SafeBank
            {
                private readonly object _a = new();
                private readonly object _b = new();

                public void TransferOne() { lock (_a) { lock (_b) { } } }
                public void TransferTwo() { lock (_a) { lock (_b) { } } }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new LockOrderDeadlockAnalyzer());
        Assert.DoesNotContain(diagnostics, d => d.Id == LockOrderDeadlockAnalyzer.DiagnosticId);
    }

    [Fact]
    public async Task CancellationPropagationAnalyzer_DroppedToken_ReportsFE0506_ForwardedIsClean()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;

            public static class Demo
            {
                public static async Task BadDroppedToken(CancellationToken ct)
                {
                    await Task.Delay(10);
                    await Task.Delay(10).ConfigureAwait(false);
                    await HelperAsync();
                }

                public static async Task GoodForwardedToken(CancellationToken ct)
                {
                    await Task.Delay(10, ct).ConfigureAwait(false);
                    await HelperAsync(ct);
                    await Task.CompletedTask;
                }

                private static Task HelperAsync(CancellationToken ct = default) => Task.CompletedTask;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new CancellationPropagationAnalyzer());

        Assert.Equal(3, diagnostics.Count(d => d.Id == CancellationPropagationAnalyzer.DiagnosticId));
    }

    [Fact]
    public async Task UncancellableAsyncLoopAnalyzer_CoversCancellationChecksAndDefaultTokens()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class LoopDemo
            {
                private readonly CancellationTokenSource _cts = new();

                public async Task BadDefaultAndNoneTokens(CancellationToken ct)
                {
                    while (true)
                    {
                        await Task.Delay(1, default);
                    }
                }

                public async Task BadNoneToken(CancellationToken ct)
                {
                    for (;;)
                    {
                        await Task.Delay(1, CancellationToken.None);
                    }
                }

                public async Task GoodParamToken(CancellationToken ct)
                {
                    while (true)
                    {
                        await Task.Delay(1, ct);
                    }
                }

                public async Task GoodIsCancellationRequested(CancellationToken ct)
                {
                    while (true)
                    {
                        if (_cts.Token.IsCancellationRequested) break;
                        await Task.Yield();
                    }
                }

                public async Task GoodThrowIfCancellationRequested(CancellationToken ct)
                {
                    while (true)
                    {
                        _cts.Token.ThrowIfCancellationRequested();
                        await Task.Yield();
                    }
                }

                public async Task GoodNonDefaultFieldToken(CancellationToken ct)
                {
                    while (true)
                    {
                        await Task.Delay(1, _cts.Token);
                    }
                }

                public async Task GoodNoAwait(CancellationToken ct)
                {
                    while (true)
                    {
                        break;
                    }
                    await Task.CompletedTask;
                }

                public async Task GoodNoTokenParam()
                {
                    while (true)
                    {
                        await Task.Yield();
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new UncancellableAsyncLoopAnalyzer());

        Assert.Equal(2, diagnostics.Count(d => d.Id == UncancellableAsyncLoopAnalyzer.DiagnosticId));
    }

    [Fact]
    public async Task ValueTaskSafetyAnalyzer_CoversDoubleAwaitAndSafeAsTask()
    {
        const string code = """
            using System.Threading.Tasks;

            public static class ValueTaskDemo
            {
                public static async Task BadDoubleAwait()
                {
                    ValueTask<int> vt = GetAsync();
                    int a = await vt;
                    int b = await vt;
                    _ = a + b;
                }

                public static async Task BadSyncResult()
                {
                    ValueTask<int> vt = GetAsync();
                    int x = vt.GetAwaiter().GetResult();
                    _ = x;
                    await Task.CompletedTask;
                }

                public static async Task GoodAsTask()
                {
                    Task<int> t = GetAsync().AsTask();
                    int a = await t;
                    int b = await t;
                    _ = a + b;
                }

                private static ValueTask<int> GetAsync() => new(42);
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new ValueTaskSafetyAnalyzer());

        Assert.True(diagnostics.Count(d => d.Id == ValueTaskSafetyAnalyzer.DiagnosticId) >= 2);
    }

    [Fact]
    public async Task DetachedTaskAndDisposedBeforeAwait_CoverLambdaScopeAndCompletedTaskFactories()
    {
        const string detachedCode = """
            using System.Threading.Tasks;
            using Ferrous.Concurrency;

            public static class DetachedDemo
            {
                public static async Task BadInsideLambda()
                {
                    await TaskScope.RunAsync(async scope =>
                    {
                        _ = Task.Run(static () => { });
                        await Task.CompletedTask;
                    });
                }
            }
            """;

        ImmutableArray<Diagnostic> detachedDiags = await AnalyzeAsync(detachedCode, new DetachedTaskAnalyzer());
        Assert.Single(detachedDiags.Where(d => d.Id == DetachedTaskAnalyzer.DetachedTaskInScopeDiagnosticId));

        const string disposedCode = """
            using System;
            using System.IO;
            using System.Threading.Tasks;

            public static class DisposedDemo
            {
                public static Task GoodCompletedTask()
                {
                    using var ms = new MemoryStream();
                    return Task.CompletedTask;
                }

                public static Task<int> GoodFromResult()
                {
                    using var ms = new MemoryStream();
                    return Task.FromResult((int)ms.Length);
                }

                public static Task GoodInsideLambda()
                {
                    using var ms = new MemoryStream();
                    Func<Task> f = () => ms.FlushAsync();
                    return Task.CompletedTask;
                }

                public static ValueTask<int> BadValueTaskConverted()
                {
                    using var ms = new MemoryStream();
                    return new ValueTask<int>(ms.ReadAsync(new byte[4], 0, 4));
                }
            }
            """;

        ImmutableArray<Diagnostic> disposedDiags = await AnalyzeAsync(disposedCode, new DisposedBeforeAwaitAnalyzer());
        Assert.Single(disposedDiags.Where(d => d.Id == DisposedBeforeAwaitAnalyzer.DiagnosticId));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, DiagnosticAnalyzer analyzer)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        var refs = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
            .Append(MetadataReference.CreateFromFile(typeof(Mutex<>).Assembly.Location))
            .ToList();

        CSharpCompilation compilation = CSharpCompilation.Create(
            "ConcurrencyV26Tests",
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([analyzer]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
