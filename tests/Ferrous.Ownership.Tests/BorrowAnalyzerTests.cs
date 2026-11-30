using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Ownership.Tests;

public sealed class BorrowAnalyzerTests
{
    [Fact]
    public async Task ConflictingMutableBorrows_RefAndBorrowMut_ReportsFE0202()
    {
        const string code = """
            using Ferrous;

            public sealed class Buffer { }

            public static class Demo
            {
                public static void Swap(ref int a, ref int b) { }
                public static void Copy([Borrow] Buffer src, [BorrowMut] Buffer dst) { }
                public static void AliasMut([BorrowMut] Buffer a, [BorrowMut] Buffer b) { }

                public static void Run()
                {
                    int x = 1;
                    Swap(ref x, ref x); // FE0202

                    var buf = new Buffer();
                    Copy(buf, buf);     // FE0202
                    AliasMut(buf, buf); // FE0202
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0202 = diagnostics.Where(d => d.Id == BorrowAnalyzer.ConflictingBorrowDiagnosticId).ToArray();
        Assert.Equal(3, fe0202.Length);
        foreach (Diagnostic diag in fe0202)
        {
            Assert.Single(diag.AdditionalLocations);
            Assert.Contains("help:", diag.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SharedBorrowsAndDistinctArguments_ReportNoFE0202()
    {
        const string code = """
            using Ferrous;

            public sealed class Buffer { }

            public static class Demo
            {
                public static void Compare([Borrow] Buffer a, [Borrow] Buffer b) { }
                public static void Copy([Borrow] Buffer src, [BorrowMut] Buffer dst) { }

                public static void Run()
                {
                    var a = new Buffer();
                    var b = new Buffer();
                    Compare(a, a); // OK: multiple shared borrows
                    Copy(a, b);    // OK: distinct locals
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.DoesNotContain(diagnostics, d => d.Id == BorrowAnalyzer.ConflictingBorrowDiagnosticId);
    }

    [Fact]
    public async Task BorrowEscape_ReturnFieldStoreAndClosureCapture_ReportsFE0203()
    {
        const string code = """
            using System;
            using Ferrous;

            public sealed class Buffer
            {
                public int Length { get; set; }
            }

            public sealed class Holder
            {
                private Buffer? _saved;

                public Buffer BadReturn([Borrow] Buffer buf) => buf; // FE0203

                public void BadStore([BorrowMut] Buffer buf)
                {
                    _saved = buf; // FE0203
                }

                public Func<int> BadCapture([Borrow] Buffer buf) => () => buf.Length; // FE0203

                public int GoodRead([Borrow] Buffer buf) => buf.Length; // OK
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0203 = diagnostics.Where(d => d.Id == BorrowAnalyzer.BorrowEscapeDiagnosticId).ToArray();
        Assert.Equal(3, fe0203.Length);
        Assert.Contains(fe0203, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("returning it", StringComparison.Ordinal));
        Assert.Contains(fe0203, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("storing it in a field or property", StringComparison.Ordinal));
        Assert.Contains(fe0203, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("capturing it in a closure", StringComparison.Ordinal));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(BorrowAttribute).Assembly.Location),
        };

        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        string sysRuntime = Path.Combine(runtimeDir, "System.Runtime.dll");
        if (File.Exists(sysRuntime))
        {
            refs.Add(MetadataReference.CreateFromFile(sysRuntime));
        }

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "BorrowAnalyzerTestsAssembly",
            syntaxTrees: [tree],
            references: refs,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([new BorrowAnalyzer()]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
