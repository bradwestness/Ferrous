using System.Collections.Immutable;
using Ferrous.Guard;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class ImmutabilityAndLeakAnalyzerTests
{
    [Fact]
    public async Task ImmutableParameterAndField_MutationsReportFE0418()
    {
        const string code = """
            using System.Collections.Generic;
            using Ferrous;

            public sealed class Profile
            {
                public string Name { get; set; } = "";
                public int Score { get; set; }
                public List<string> Tags { get; } = new();
                public int[] Scores { get; } = new int[4];
            }

            public sealed class Service
            {
                [Immutable]
                private readonly Profile _profile;

                public Service(Profile profile)
                {
                    _profile = profile; // OK in ctor
                }

                public void Bad([Immutable] Profile p)
                {
                    p.Name = "changed";      // FE0418
                    p.Score++;               // FE0418
                    p.Tags.Add("admin");     // FE0418
                    p.Scores[0] = 10;        // FE0418
                    _profile.Tags.Clear();   // FE0418
                }

                public int GoodRead([Immutable] Profile p) => p.Name.Length + p.Tags.Count + _profile.Score;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new ImmutabilityAnalyzer());

        Assert.Equal(5, diagnostics.Count(d => d.Id == ImmutabilityAnalyzer.ImmutableMutationDiagnosticId));
    }

    [Fact]
    public async Task UndisposedScopeGuardOrDisposable_OnEarlyReturn_ReportsFE0419()
    {
        const string code = """
            using System;
            using System.IO;
            using Ferrous;
            using Ferrous.Guard;

            public static class Demo
            {
                public static void Consume([Consuming] MemoryStream ms) => ms.Dispose();

                public static void BadEarlyReturn(bool exitEarly)
                {
                    var ms = new MemoryStream(); // FE0419 (leaks on early return)
                    if (exitEarly)
                    {
                        return;
                    }

                    ms.Dispose();
                }

                public static void BadScopeGuard()
                {
                    var guard = ScopeGuard.Defer(static () => { }); // FE0419 (forgot using)
                }

                public static void BadLeaveOpen()
                {
                    var ms = new MemoryStream(); // FE0419 (StreamReader has leaveOpen: true)
                    using var reader = new StreamReader(ms, leaveOpen: true);
                }

                public static MemoryStream GoodPatterns()
                {
                    using var g = ScopeGuard.Defer(static () => { }); // OK (using var)

                    var owned = new MemoryStream();
                    using var reader = new StreamReader(owned); // OK (ownership transferred)

                    var consumed = new MemoryStream();
                    Consume(consumed); // OK ([Consuming])

                    var returned = new MemoryStream();
                    return returned; // OK (returned)
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new ResourceLeakAnalyzer());

        Assert.Equal(3, diagnostics.Count(d => d.Id == ResourceLeakAnalyzer.ResourceLeakDiagnosticId));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, DiagnosticAnalyzer analyzer)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(ImmutableAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ScopeGuard).Assembly.Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "ImmutabilityAndLeakTestsAssembly",
            syntaxTrees: [tree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([analyzer]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
