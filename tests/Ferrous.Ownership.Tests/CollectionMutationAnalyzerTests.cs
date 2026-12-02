using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Ownership.Tests;

public sealed class CollectionMutationAnalyzerTests
{
    [Fact]
    public async Task CollectionsMarshalAsSpan_MutatedWhileSpanLive_ReportsFE0204()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Runtime.InteropServices;

            public static class Demo
            {
                public static int BadSpan()
                {
                    var list = new List<int> { 1, 2, 3 };
                    Span<int> span = CollectionsMarshal.AsSpan(list);
                    list.Add(4);
                    return span[0];
                }

                public static void SafeSpanUsedBeforeMutation()
                {
                    var list = new List<int> { 1, 2, 3 };
                    Span<int> span = CollectionsMarshal.AsSpan(list);
                    span[0] = 42;
                    list.Add(4);
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0204 = diagnostics.Where(d => d.Id == CollectionMutationAnalyzer.DiagnosticId).ToArray();
        Assert.Single(fe0204);
        Assert.Single(fe0204[0].AdditionalLocations);
        string msg = fe0204[0].GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("list", msg, StringComparison.Ordinal);
        Assert.Contains("span", msg, StringComparison.Ordinal);
        Assert.Contains("help:", msg, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollectionsMarshalGetValueRef_MutatedWhileRefLive_ReportsFE0204()
    {
        const string code = """
            using System.Collections.Generic;
            using System.Runtime.InteropServices;

            public static class Demo
            {
                public static void BadDictRef()
                {
                    var dict = new Dictionary<string, int> { ["a"] = 1 };
                    ref int slot = ref CollectionsMarshal.GetValueRefOrNullRef(dict, "a");
                    dict["b"] = 2;
                    slot = 99;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Single(diagnostics, d => d.Id == CollectionMutationAnalyzer.DiagnosticId);
    }

    [Fact]
    public async Task ForEachLoop_MutatingIteratedCollection_ReportsFE0204_UnlessBreaking()
    {
        const string code = """
            using System.Collections.Generic;

            public static class Demo
            {
                public static void BadForEach(List<int> items)
                {
                    foreach (int item in items)
                    {
                        if (item == 0)
                        {
                            items.Remove(item);
                        }
                    }
                }

                public static void SafeForEachBreak(List<int> items)
                {
                    foreach (int item in items)
                    {
                        if (item == 0)
                        {
                            items.Remove(item);
                            items.Add(1);
                            break;
                        }
                    }
                }

                public static void SafeDictionaryRemove(Dictionary<string, int> map)
                {
                    foreach (KeyValuePair<string, int> kv in map)
                    {
                        if (kv.Value == 0)
                        {
                            map.Remove(kv.Key);
                        }
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0204 = diagnostics.Where(d => d.Id == CollectionMutationAnalyzer.DiagnosticId).ToArray();
        Assert.Single(fe0204);
        Assert.Contains("foreach enumerator", fe0204[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForEach_MutatingSameFieldOnDifferentReceiver_DoesNotReportFE0204()
    {
        const string code = """
            using System.Collections.Generic;

            public sealed class Policy
            {
                private List<string> _paths = new();

                public Policy Clone()
                {
                    var cloned = new Policy();
                    foreach (string path in this._paths)
                    {
                        cloned._paths.Add(path);
                    }

                    return cloned;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Assert.DoesNotContain(diagnostics, d => d.Id == CollectionMutationAnalyzer.DiagnosticId);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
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

        CSharpCompilation compilation = CSharpCompilation.Create(
            "CollectionMutationTests",
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([new CollectionMutationAnalyzer()]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
