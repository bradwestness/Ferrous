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
                    await HelperAsync();
                }

                public static async Task GoodForwardedToken(CancellationToken ct)
                {
                    await Task.Delay(10, ct);
                    await HelperAsync(ct);
                }

                private static Task HelperAsync(CancellationToken ct = default) => Task.CompletedTask;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new CancellationPropagationAnalyzer());

        Assert.Equal(2, diagnostics.Count(d => d.Id == CancellationPropagationAnalyzer.DiagnosticId));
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
