using System.Collections.Immutable;
using System.Globalization;
using System.Threading.Channels;
using Ferrous.Concurrency.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class ConcurrencyV25Tests
{
    [Fact]
    public async Task MutableCapturedLocal_InParallelOrTaskRun_ReportsFE0500_InterlockedIsClean()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;

            public static class Demo
            {
                public static void BadRace()
                {
                    int count = 0;
                    Parallel.For(0, 10, _ => count++);
                    _ = Task.Run(() => count += 2);
                }

                public static void SafeInterlocked()
                {
                    int count = 0;
                    Parallel.For(0, 10, _ => Interlocked.Increment(ref count));
                    _ = Task.Run(() => _ = Volatile.Read(ref count));
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new ConcurrencyAnalyzer());

        Assert.Equal(2, diagnostics.Count(d => d.Id == FerrousDiagnostics.ThreadConfinedCapture));
    }

    [Fact]
    public async Task TransitiveThreadConfinedFields_AndNewBoundaries_ReportsFE0500()
    {
        const string code = """
            using System.Collections.Generic;
            using System.Threading.Channels;
            using System.Threading.Tasks;
            using Ferrous;
            using Ferrous.Concurrency;

            public sealed class WrapperDto
            {
                public List<int> Items { get; } = new();
            }

            public readonly struct SafeDto
            {
                public int Id { get; init; }
                public string Name { get; init; }
            }

            public static class Demo
            {
                public static async Task RunAsync(ChannelWriter<WrapperDto> writer, Mutex<List<int>> mutex)
                {
                    var bad = new WrapperDto();
                    var safe = new SafeDto { Id = 1, Name = "ok" };

                    _ = Task.Factory.StartNew(() => _ = bad.Items.Count);
                    await writer.WriteAsync(bad);
                    _ = writer.TryWrite(bad);

                    // Safe: immutable struct and Mutex<T> wrapper
                    _ = Task.Run(() => _ = safe.Id);
                    _ = Task.Run(() =>
                    {
                        using var g = mutex.Lock();
                        _ = g.Value.Count;
                    });
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new ConcurrencyAnalyzer());

        Assert.Equal(3, diagnostics.Count(d => d.Id == FerrousDiagnostics.ThreadConfinedCapture));
    }

    [Fact]
    public async Task MutableStaticAutoProperties_ReportFE0501_ImmutableStaticPropertyIsClean()
    {
        const string code = """
            using System.Collections.Generic;
            using System.Collections.Immutable;

            public static class Globals
            {
                public static int Counter { get; set; }
                public static List<string> Items { get; } = new();
                public static ImmutableArray<string> SafeItems { get; } = ImmutableArray<string>.Empty;
                public static string SafeName { get; } = "ferrous";
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new ConcurrencyAnalyzer());

        Diagnostic[] fe0501 = diagnostics.Where(d => d.Id == FerrousDiagnostics.MutableStaticState).ToArray();
        Assert.Equal(2, fe0501.Length);
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("Counter", StringComparison.Ordinal));
        Assert.Contains(fe0501, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("Items", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UsingResource_DisposedBeforeUnawaitedReturnedTask_ReportsFE0504()
    {
        const string code = """
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;

            public static class Demo
            {
                public static Task BadCts()
                {
                    using var cts = new CancellationTokenSource();
                    return Task.Delay(10, cts.Token);
                }

                public static Task<int> BadUsingBlock()
                {
                    using (var ms = new MemoryStream())
                    {
                        return ms.ReadAsync(new byte[4], 0, 4);
                    }
                }

                public static async Task GoodAsyncAwait()
                {
                    using var cts = new CancellationTokenSource();
                    await Task.Delay(10, cts.Token);
                }

                public static Task GoodCompletedTask()
                {
                    using var cts = new CancellationTokenSource();
                    _ = cts.Token;
                    return Task.CompletedTask;
                }

                public static Task GoodUnrelatedResource()
                {
                    using var cts = new CancellationTokenSource();
                    _ = cts.IsCancellationRequested;
                    return Task.Delay(10);
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new DisposedBeforeAwaitAnalyzer());

        Diagnostic[] fe0504 = diagnostics.Where(d => d.Id == DisposedBeforeAwaitAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(2, fe0504.Length);
        foreach (Diagnostic d in fe0504)
        {
            Assert.Single(d.AdditionalLocations);
            Assert.Contains("help:", d.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, DiagnosticAnalyzer analyzer)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        var refs = new List<MetadataReference>();
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!asm.IsDynamic && !string.IsNullOrEmpty(asm.Location))
            {
                refs.Add(MetadataReference.CreateFromFile(asm.Location));
            }
        }

        // Ensure Ferrous.Core, Ferrous.Concurrency, System.Threading.Channels, and System.Threading.Tasks.Parallel are loaded
        var explicitLocations = new[]
        {
            typeof(ThreadConfinedAttribute).Assembly.Location,
            typeof(Mutex<>).Assembly.Location,
            typeof(ChannelWriter<>).Assembly.Location,
            typeof(Parallel).Assembly.Location,
            typeof(ThreadPool).Assembly.Location,
            typeof(Thread).Assembly.Location,
        };
        var seen = new HashSet<string>(
            AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(static a => a.Location),
            StringComparer.OrdinalIgnoreCase);
        foreach (string location in explicitLocations)
        {
            if (seen.Add(location))
            {
                refs.Add(MetadataReference.CreateFromFile(location));
            }
        }

        CSharpCompilation compilation = CSharpCompilation.Create(
            "ConcurrencyV25Tests",
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([analyzer]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
