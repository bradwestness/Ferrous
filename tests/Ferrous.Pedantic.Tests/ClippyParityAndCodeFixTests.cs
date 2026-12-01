using System.Collections.Immutable;
using Ferrous.CodeFixes;
using Ferrous.Concurrency.Analyzers;
using Ferrous.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class ClippyParityAndCodeFixTests
{
    [Fact]
    public void ClippyParityAnalyzer_ReportsFE0423ThroughFE0427_AndDetachedTaskFE0503()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;
            using Ferrous;
            using Ferrous.Concurrency;
            using Ferrous.Results;

            [DiscriminatedUnion]
            public readonly partial struct HugeUnion
            {
                public static partial HugeUnion Big(int a, int b, int c, int d, int e, int f, int g, int h, int i);
                public static partial HugeUnion Empty();
            }

            public static class Demo
            {
                public static int TodoStub() => throw new NotImplementedException();

                public static bool NeedlessMaterialize(IEnumerable<int> xs)
                {
                    _ = xs.ToList().Count;
                    _ = xs.ToArray().Any();
                    return xs.Count() > 0;
                }

                public static void StrayPrint() => Console.WriteLine("debug");

                public static int GuardedUnwrap(Result<int, string> r, Option<int> o)
                {
                    if (r.IsOk)
                    {
                        return r.Unwrap();
                    }

                    if (o.IsSome)
                    {
                        return o.Unwrap();
                    }

                    if (r.IsErr)
                    {
                        _ = r.UnwrapErr();
                    }

                    return 0;
                }

                public static async Task DetachedTaskInScope()
                {
                    await using var scope = new TaskScope();
                    _ = Task.Run(() => 42);
                    await scope.WaitAllAsync();
                }
            }
            """;

        CompileResult result = CompileAssert.Fails(
            code,
            ClippyParityAnalyzer.LargeUnionVariantDiagnosticId,
            ClippyParityAnalyzer.UnimplementedStubDiagnosticId,
            ClippyParityAnalyzer.NeedlessCollectDiagnosticId,
            ClippyParityAnalyzer.PrintStdoutInLibraryDiagnosticId,
            ClippyParityAnalyzer.UnnecessaryUnwrapDiagnosticId,
            DetachedTaskAnalyzer.DetachedTaskInScopeDiagnosticId);

        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.LargeUnionVariant);
        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.NotImplementedStub);
        Assert.Equal(3, result.Diagnostics.Count(static d => d.Id == FerrousDiagnostics.NeedlessCollectionAllocation));
        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.ConsoleWriteInLibrary);
        Assert.Equal(3, result.Diagnostics.Count(static d => d.Id == FerrousDiagnostics.UnnecessaryUnwrap));
        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.DetachedTaskInScope);
    }

    [Fact]
    public async Task SafetyCodeFixProvider_AppliesAllSevenFixesCleanly()
    {
        string fixedAsyncVoid = await ApplyFixAsync(
            "using System.Threading.Tasks; public class C { public async void Go() { await Task.Yield(); } }",
            FerrousDiagnostics.AsyncVoid,
            "void");
        Assert.Contains("async Task Go()", fixedAsyncVoid, StringComparison.Ordinal);

        string fixedSyncOverAsync = await ApplyFixAsync(
            "using System.Threading.Tasks; public class C { public async Task<int> Go(Task<int> t) => t.Result; }",
            FerrousDiagnostics.SyncOverAsync,
            "t.Result");
        Assert.Contains("await t", fixedSyncOverAsync, StringComparison.Ordinal);

        string fixedSleep = await ApplyFixAsync(
            "using System.Threading; using System.Threading.Tasks; public class C { public async Task Go() { Thread.Sleep(10); } }",
            FerrousDiagnostics.SyncOverAsync,
            "Thread.Sleep(10)");
        Assert.Contains("await Task.Delay(10)", fixedSleep, StringComparison.Ordinal);

        string fixedChecked = await ApplyFixAsync(
            "public class C { public int Add(int a, int b) => a + b; }",
            FerrousDiagnostics.UncheckedArithmetic,
            "a + b");
        Assert.Contains("checked(a + b)", fixedChecked, StringComparison.Ordinal);

        string fixedSafety = await ApplyFixAsync(
            "public class C { public void Go() { unsafe { } } }",
            FerrousDiagnostics.UndocumentedUnsafe,
            "unsafe");
        Assert.Contains("// SAFETY:", fixedSafety, StringComparison.Ordinal);

        string fixedGet = await ApplyFixAsync(
            "public class C { public int First(int[] arr) => arr[0]; }",
            FerrousDiagnostics.UncheckedIndexing,
            "arr[0]");
        Assert.Contains("arr.Get(0)", fixedGet, StringComparison.Ordinal);

        string fixedMutex = await ApplyFixAsync(
            "public class C { public static int Counter = 0; }",
            FerrousDiagnostics.MutableStaticState,
            "Counter");
        Assert.Contains("Mutex<int>", fixedMutex, StringComparison.Ordinal);
        Assert.Contains("readonly", fixedMutex, StringComparison.Ordinal);
    }

    private static async Task<string> ApplyFixAsync(string source, string diagnosticId, string tokenText)
    {
        using var workspace = new AdhocWorkspace();
        ProjectId projectId = ProjectId.CreateNewId();
        DocumentId docId = DocumentId.CreateNewId(projectId);
        Solution solution = workspace.CurrentSolution
            .AddProject(projectId, "FixTest", "FixTest", LanguageNames.CSharp)
            .AddDocument(docId, "Test.cs", SourceText.From(source));

        Document document = solution.GetDocument(docId)!;
        int start = source.IndexOf(tokenText, StringComparison.Ordinal);
        var span = new TextSpan(start, tokenText.Length);
        SyntaxTree? tree = await document.GetSyntaxTreeAsync();
        Location loc = Location.Create(tree!, span);

        var descriptor = new DiagnosticDescriptor(diagnosticId, "t", "m", "Usage", DiagnosticSeverity.Warning, true);
        Diagnostic diag = Diagnostic.Create(descriptor, loc);

        var actions = new List<CodeAction>();
        var provider = new SafetyCodeFixProvider();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(
            document,
            diag,
            (action, _) => actions.Add(action),
            CancellationToken.None));

        Assert.NotEmpty(actions);
        ImmutableArray<CodeActionOperation> ops = await actions[0].GetOperationsAsync(CancellationToken.None);
        ApplyChangesOperation apply = Assert.IsType<ApplyChangesOperation>(ops.Single());
        Document updated = apply.ChangedSolution.GetDocument(docId)!;
        SourceText updatedText = await updated.GetTextAsync();
        return updatedText.ToString();
    }
}
