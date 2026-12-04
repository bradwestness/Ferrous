using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Ownership.Tests;

public sealed class GuardStructCopyAnalyzerTests
{
    private const string Preamble = """
        using System;
        using Ferrous;

        [MustUse("Dispose guard")]
        public struct FakeAsyncGuard : IDisposable
        {
            public int Token { get; init; }
            public void Dispose() { }
        }

        [MustUse("Dispose ref guard")]
        public ref struct FakeSyncGuard
        {
            public void Dispose() { }
        }

        [MustUse("Non-disposable result")]
        public readonly struct FakeResult
        {
            public int Value { get; init; }
        }

        public struct UnannotatedDisposable : IDisposable
        {
            public void Dispose() { }
        }
        """;

    [Fact]
    public async Task CopyingMustUseDisposableGuardStruct_ViaLocalFieldArgWithBoxOrTuple_ReportsFE0205()
    {
        string code = Preamble + """

            public sealed class Holder
            {
                private FakeAsyncGuard _stored;

                public void BadCopies()
                {
                    using var guard = Acquire();
                    var copy1 = guard;          // FE0205 (variable initializer)
                    _stored = guard;            // FE0205 (simple assignment)
                    TakeByValue(guard);         // FE0205 (by-value argument)
                    var copy2 = guard with { }; // FE0205 (with expression)
                    IDisposable boxed = guard;  // FE0205 (boxing conversion)
                    var tuple = (guard, 1);     // FE0205 (tuple element)
                    _ = copy1;
                    _ = copy2;
                    _ = boxed;
                    _ = tuple;
                }

                public void BadRefStructCopies()
                {
                    using var sync = AcquireSync();
                    var copy = sync;            // FE0205 (ref struct local copy)
                    TakeSyncByValue(sync);      // FE0205 (ref struct by-value arg)
                    _ = copy;
                }

                private static FakeAsyncGuard Acquire() => new();
                private static FakeSyncGuard AcquireSync() => new();
                private static void TakeByValue(FakeAsyncGuard g) => g.Dispose();
                private static void TakeSyncByValue(FakeSyncGuard g) => g.Dispose();
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(8, fe0205.Length);
        foreach (Diagnostic diag in fe0205)
        {
            string msg = diag.GetMessage(CultureInfo.InvariantCulture);
            Assert.Contains("help:", msg, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LegitimateGuardPatterns_UsingRefInReturnOutAndNonGuards_ReportNoFE0205()
    {
        string code = Preamble + """

            public sealed class ValidUsage
            {
                public FakeAsyncGuard GoodFactoryReturn()
                {
                    var guard = Acquire();
                    return guard;
                }

                public bool GoodTryAcquire(out FakeAsyncGuard guard)
                {
                    var local = Acquire();
                    guard = local;
                    return true;
                }

                public void GoodSingleOwnerAndBorrows()
                {
                    using var guard = Acquire();
                    TakeByIn(in guard);
                    _ = guard.Token;

                    var manual = Acquire();
                    try
                    {
                        TakeByRef(ref manual);
                        _ = manual.Token;
                    }
                    finally
                    {
                        manual.Dispose();
                    }

                    var scoped = Acquire();
                    using (scoped)
                    {
                        _ = scoped.Token;
                    }

                    var sync = AcquireSync();
                    try
                    {
                        TakeSyncByRef(ref sync);
                    }
                    finally
                    {
                        sync.Dispose();
                    }

                    // Non-disposable [MustUse] struct (like Result<T, E>) is fine to copy.
                    var res = new FakeResult { Value = 1 };
                    var resCopy = res;
                    _ = resCopy;

                    // Unannotated disposable struct is not flagged by FE0205.
                    var plain = new UnannotatedDisposable();
                    var plainCopy = plain;
                    plainCopy.Dispose();
                    plain.Dispose();
                }

                private static FakeAsyncGuard Acquire() => new();
                private static FakeSyncGuard AcquireSync() => new();
                private static void TakeByRef(ref FakeAsyncGuard g) => _ = g.Token;
                private static void TakeByIn(in FakeAsyncGuard g) => _ = g.Token;
                private static void TakeSyncByRef(ref FakeSyncGuard g) { }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Empty(diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId));
    }

    [Fact]
    public async Task GuardStructCopyAnalyzer_ParenthesizedBoxAndMultipleAttributes_ReportsFE0205()
    {
        const string code = """
            using System;
            using Ferrous;

            public interface IMarker { }

            [Serializable]
            [MustUse]
            public readonly struct AnnotatedGuard : IMarker, IDisposable
            {
                public void Dispose() { }
            }

            [Serializable]
            public readonly struct UnannotatedOnly : IMarker
            {
            }

            public static class Caller
            {
                public static void BadCopies()
                {
                    using var guard = new AnnotatedGuard();
                    var copy1 = (guard);
                    object boxed = (guard);
                    _ = copy1;
                    _ = boxed;

                    var other = new UnannotatedOnly();
                    var okCopy = (other);
                    _ = okCopy;
                }

                public static AnnotatedGuard GoodParenthesizedReturn()
                {
                    var guard = new AnnotatedGuard();
                    return (guard);
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Equal(2, diagnostics.Count(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p)),
            MetadataReference.CreateFromFile(typeof(MustUseAttribute).Assembly.Location),
        ];

        var compilation = CSharpCompilation.Create(
            assemblyName: "GuardStructCopyTests",
            syntaxTrees: [tree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        ImmutableArray<Diagnostic> compilerDiags = compilation.GetDiagnostics();
        Assert.Empty(compilerDiags.Where(d => d.Severity == DiagnosticSeverity.Error));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([new GuardStructCopyAnalyzer()]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
