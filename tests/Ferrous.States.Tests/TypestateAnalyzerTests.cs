using System.Collections.Immutable;
using System.Globalization;
using Ferrous.Ownership;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.States.Tests;

public sealed class TypestateAnalyzerTests
{
    [Fact]
    public async Task DirectConstructionOfNonInitialTypestate_ReportsFE0300()
    {
        const string code = """
            using Ferrous;

            [Typestate(IsInitial = true)]
            public sealed class Draft
            {
                [ConsumesSelf]
                public Published Publish() => new Published();
            }

            [Typestate]
            public sealed class Published { }

            public static class Demo
            {
                public static void Run()
                {
                    _ = new Draft();      // OK: initial state
                    _ = new Published();  // FE0300: non-initial state
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic diag = Assert.Single(diagnostics, d => d.Id == TypestateAnalyzer.DirectConstructionDiagnosticId);
        Assert.Contains("help:", diag.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Equal("https://github.com/bradwestness/Ferrous/wiki/Typestate-Protocol", diag.Descriptor.HelpLinkUri);
    }

    [Fact]
    public async Task TransitionMethodMissingConsumesSelf_ReportsFE0301()
    {
        const string code = """
            using Ferrous;

            [Typestate(IsInitial = true)]
            public sealed class Unauthenticated
            {
                public Authenticated Login() => new Authenticated();
            }

            [Typestate]
            public sealed class Authenticated { }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Single(diagnostics, d => d.Id == TypestateAnalyzer.MissingConsumesSelfDiagnosticId);
    }

    [Fact]
    public async Task DiscardedTransitionResult_ReportsFE0302()
    {
        const string code = """
            using Ferrous;

            [Typestate(IsInitial = true)]
            public sealed class Draft
            {
                [ConsumesSelf]
                public Published Publish() => new Published();
            }

            [Typestate]
            public sealed class Published { }

            public static class Demo
            {
                public static void Run()
                {
                    var draft = new Draft();
                    draft.Publish();
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Single(diagnostics, d => d.Id == TypestateAnalyzer.DiscardedTransitionDiagnosticId);
    }

    [Fact]
    public async Task NonTerminalTypestate_DroppedWithoutTransition_ReportsFE0303_AndTerminalStatePasses()
    {
        const string code = """
            using Ferrous;

            [Typestate(IsInitial = true)]
            public sealed class Draft
            {
                [ConsumesSelf]
                public Published Publish() => new Published();
            }

            [Typestate]
            [TerminalState]
            public sealed class Published
            {
                [ConsumesSelf]
                public Archived Archive() => new Archived();
            }

            [Typestate]
            [TerminalState]
            public sealed class Archived { }

            public static class Demo
            {
                public static void Consume([Consuming] Draft d) { }

                public static void Leaked()
                {
                    var draft = new Draft(); // FE0303
                }

                public static void ConditionalLeak(bool flag)
                {
                    var draft = new Draft(); // FE0303 (leaks on else path)
                    if (flag)
                    {
                        _ = draft.Publish();
                    }
                }

                public static void ValidTransitionToTerminal()
                {
                    var draft = new Draft();
                    var published = draft.Publish(); // OK: [TerminalState]
                }

                public static void ValidConsumedByParam()
                {
                    var draft = new Draft();
                    Consume(draft); // OK
                }

                public static Draft ValidReturned()
                {
                    var draft = new Draft();
                    return draft; // OK
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0303 = diagnostics.Where(d => d.Id == TypestateAnalyzer.LeakedTypestateDiagnosticId).ToArray();
        Assert.Equal(2, fe0303.Length);
        Assert.All(fe0303, d => Assert.Contains("help:", d.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidLinearProtocolWithOwnershipAndStates_PassesCleanly_AndFlagsStaleUse()
    {
        const string code = """
            using Ferrous;

            [Typestate(IsInitial = true)]
            public sealed class Draft
            {
                public string Body { get; set; } = "";

                [ConsumesSelf]
                public Published Publish() => new Published();
            }

            [Typestate]
            public sealed class Published
            {
                [ConsumesSelf]
                public Archived Archive() => new Archived();
            }

            [Typestate]
            public sealed class Archived { }

            public static class Demo
            {
                public static Archived ValidFlow()
                {
                    var draft = new Draft();
                    var published = draft.Publish();
                    return published.Archive();
                }

                public static Archived InvalidReuse()
                {
                    var draft = new Draft();
                    var published = draft.Publish();
                    _ = draft.Body;
                    return published.Archive();
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, includeOwnership: true);

        Assert.DoesNotContain(diagnostics, d => d.Id.StartsWith("FE03", StringComparison.Ordinal));
        Assert.Single(diagnostics, d => d.Id == OwnershipAnalyzer.UseAfterMoveDiagnosticId);
    }

    [Fact]
    public async Task SameStateMethod_InternalFactory_AndNonTransitionCalls_ReportNoDiagnostics()
    {
        const string code = """
            using Ferrous;

            [Typestate(IsInitial = true)]
            public sealed class Draft
            {
                public Draft WithTitle(string title) => this;

                public void Ping() { }

                [ConsumesSelf]
                public int FinalizeCount() => 1;
            }

            [Typestate]
            public sealed class Published
            {
                public static Published CreateInternal() => new Published();
            }

            public static class Demo
            {
                public static void Run()
                {
                    var draft = new Draft();
                    draft.Ping();
                    draft.FinalizeCount();
                    _ = draft.WithTitle("hello");
                    _ = Published.CreateInternal();
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.DoesNotContain(diagnostics, d => d.Id.StartsWith("FE03", StringComparison.Ordinal));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, bool includeOwnership = false)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(TypestateAttribute).Assembly.Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "TypestateTestAssembly",
            syntaxTrees: [tree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        ImmutableArray<DiagnosticAnalyzer> analyzers = includeOwnership
            ? [new TypestateAnalyzer(), new OwnershipAnalyzer()]
            : [new TypestateAnalyzer()];

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers(analyzers);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
