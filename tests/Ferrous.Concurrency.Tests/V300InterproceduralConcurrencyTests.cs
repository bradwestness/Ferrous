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
        Assert.Contains(diags, d => d.Id == "FE0505");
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
        Assert.DoesNotContain(diags, d => d.Id == "FE0505");
    }

    [Fact]
    public async Task LockAcrossAwait_HelperAcquireAndHelperRelease_TrackedInterprocedurally()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class Worker
            {
                private readonly SemaphoreSlim _sem = new(1, 1);

                private void Acquire() => _sem.Wait();
                private void Release() => _sem.Release();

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
        Assert.Single(diags, d => d.Id == "FE0502");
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
