using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Ownership.Tests;

public sealed class BorrowV26Tests
{
    [Fact]
    public async Task MultiStatementRefAlias_MutatedWhileRefLive_ReportsFE0202()
    {
        const string code = """
            public static class Demo
            {
                public static int BadAlias()
                {
                    int x = 1;
                    ref int r = ref x;
                    x = 2;
                    return r;
                }

                public static int SafeSequential()
                {
                    int x = 1;
                    ref int r = ref x;
                    int snapshot = r;
                    x = 2;
                    return snapshot + x;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Single(diagnostics, d => d.Id == BorrowAnalyzer.ConflictingBorrowDiagnosticId);
    }

    [Fact]
    public async Task BorrowEscape_ViaLocalAliasAndCollectionStore_ReportsFE0203()
    {
        const string code = """
            using System.Collections.Generic;
            using Ferrous;

            public sealed class Buffer { }

            public sealed class Holder
            {
                private readonly List<Buffer> _buffers = new();
                private readonly Buffer[] _array = new Buffer[2];

                public Buffer BadAliasReturn([Borrow] Buffer buf)
                {
                    var alias = buf;
                    return alias;
                }

                public void BadCollectionAdd([Borrow] Buffer buf)
                {
                    _buffers.Add(buf);
                }

                public void BadArrayStore([Borrow] Buffer buf)
                {
                    var alias = buf;
                    _array[0] = alias;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Equal(3, diagnostics.Count(d => d.Id == BorrowAnalyzer.BorrowEscapeDiagnosticId));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        var refs = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
            .Append(MetadataReference.CreateFromFile(typeof(BorrowAttribute).Assembly.Location))
            .ToList();

        CSharpCompilation compilation = CSharpCompilation.Create(
            "BorrowV26Tests",
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([new BorrowAnalyzer()]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
