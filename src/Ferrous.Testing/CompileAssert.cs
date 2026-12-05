using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ferrous.Concurrency;
using Ferrous.Guard;
using Ferrous.Results;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ferrous.Testing;

/// <summary>
/// In-memory Roslyn compile-pass and compile-fail test harness inspired by Rust's <c>trybuild</c>.
/// Verifies that C# snippets targeting <c>[Typestate]</c>, <c>[Consuming]</c>, <c>[BorrowMut]</c>,
/// <c>[NoDefault]</c>, <c>[Closed]</c>, and other Ferrous contracts either compile cleanly or fail
/// with specific expected diagnostic IDs.
/// </summary>
public static class CompileAssert
{
    /// <summary>
    /// Compiles <paramref name="source"/> with Ferrous source generators and analyzers and asserts
    /// that compilation produces no error diagnostics (and no warnings when
    /// <see cref="CompileAssertOptions.TreatWarningsAsErrors"/> is enabled).
    /// </summary>
    /// <param name="source">The C# source code to compile.</param>
    /// <param name="options">Optional compilation configuration.</param>
    /// <returns>The resulting diagnostics and generated sources.</returns>
    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    public static CompileResult Succeeds(string source, CompileAssertOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        CompileAssertOptions opts = options ?? new CompileAssertOptions();
        CompileResult result = Compile(source, opts);

        DiagnosticSeverity failureThreshold = opts.TreatWarningsAsErrors
            ? DiagnosticSeverity.Warning
            : DiagnosticSeverity.Error;

        ImmutableArray<Diagnostic> failures =
        [
            .. result.Diagnostics.Where(d => d.Severity >= failureThreshold),
        ];

        if (failures.Length > 0)
        {
            throw new FerrousAssertionException(
                $"Expected compilation to succeed, but found {failures.Length} diagnostic(s):\n{FormatDiagnostics(failures)}");
        }

        return result;
    }

    /// <summary>
    /// Compiles <paramref name="source"/> with Ferrous source generators and analyzers and asserts
    /// that every diagnostic ID in <paramref name="expectedDiagnosticIds"/> is emitted
    /// (or that at least one error/Ferrous diagnostic is emitted when no IDs are specified).
    /// </summary>
    /// <param name="source">The C# source code expected to fail compilation or emit diagnostics.</param>
    /// <param name="expectedDiagnosticIds">Expected diagnostic IDs (e.g., <c>"FE0200"</c>, <c>"FE0300"</c>).</param>
    /// <returns>The resulting diagnostics and generated sources.</returns>
    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    public static CompileResult Fails(string source, params string[] expectedDiagnosticIds)
    {
        return Fails(source, options: null, expectedDiagnosticIds);
    }

    /// <summary>
    /// Compiles <paramref name="source"/> with the specified <paramref name="options"/> and asserts
    /// that every diagnostic ID in <paramref name="expectedDiagnosticIds"/> is emitted.
    /// </summary>
    /// <param name="source">The C# source code expected to fail compilation or emit diagnostics.</param>
    /// <param name="options">Optional compilation configuration.</param>
    /// <param name="expectedDiagnosticIds">Expected diagnostic IDs (e.g., <c>"FE0200"</c>, <c>"FE0300"</c>).</param>
    /// <returns>The resulting diagnostics and generated sources.</returns>
    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    public static CompileResult Fails(string source, CompileAssertOptions? options, params string[] expectedDiagnosticIds)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(expectedDiagnosticIds);

        CompileAssertOptions opts = options ?? new CompileAssertOptions();
        CompileResult result = Compile(source, opts);

        if (expectedDiagnosticIds.Length == 0)
        {
            bool hasFailure = result.Diagnostics.Any(static d =>
                d.Severity == DiagnosticSeverity.Error || d.Id.StartsWith("FE", StringComparison.Ordinal));
            if (!hasFailure)
            {
                throw new FerrousAssertionException(
                    "Expected compilation to fail with at least one error or Ferrous diagnostic, but it succeeded cleanly.");
            }

            return result;
        }

        var actualIds = new HashSet<string>(result.Diagnostics.Select(static d => d.Id), StringComparer.Ordinal);
        string[] missing = [.. expectedDiagnosticIds.Where(id => !actualIds.Contains(id))];
        if (missing.Length > 0)
        {
            string emitted = result.Diagnostics.Length == 0
                ? "  (none)"
                : FormatDiagnostics(result.Diagnostics);
            throw new FerrousAssertionException(
                $"Expected diagnostic(s) [{string.Join(", ", missing)}] were not reported.\nEmitted diagnostics:\n{emitted}");
        }

        return result;
    }

    /// <summary>
    /// Compiles <paramref name="markedSource"/> containing <c>[|...|]</c> span markers and verifies
    /// that compilation produces zero C# compiler errors and that diagnostics with <paramref name="diagnosticId"/>
    /// match every marked span exactly (with no extra or missing spans).
    /// </summary>
    /// <param name="markedSource">C# source code with <c>[|...|]</c> markers around expected diagnostic spans.</param>
    /// <param name="diagnosticId">The expected Ferrous diagnostic ID (e.g., <c>"FE0432"</c>).</param>
    /// <param name="options">Optional compilation configuration.</param>
    /// <returns>The resulting diagnostics and generated sources.</returns>
    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    public static CompileResult VerifySpans(
        string markedSource,
        string diagnosticId,
        CompileAssertOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(markedSource);
        ArgumentNullException.ThrowIfNull(diagnosticId);

        (string source, List<Microsoft.CodeAnalysis.Text.TextSpan> expectedSpans) = ParseMarkedSpans(markedSource);
        CompileAssertOptions opts = options ?? new CompileAssertOptions();
        CompileResult result = Compile(source, opts);

        ImmutableArray<Diagnostic> compilerErrors =
        [
            .. result.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error && d.Id.StartsWith("CS", StringComparison.Ordinal)),
        ];
        if (compilerErrors.Length > 0)
        {
            throw new FerrousAssertionException(
                $"Expected test source to compile without C# errors, but found:\n{FormatDiagnostics(compilerErrors)}");
        }

        List<Diagnostic> actual = result.Diagnostics
            .Where(d => d.Id.Equals(diagnosticId, StringComparison.Ordinal))
            .OrderBy(static d => d.Location.SourceSpan.Start)
            .ToList();

        if (actual.Count != expectedSpans.Count)
        {
            throw new FerrousAssertionException(
                $"Expected {expectedSpans.Count} '{diagnosticId}' diagnostic(s), but found {actual.Count}:\n{FormatDiagnostics([.. actual])}");
        }

        for (int i = 0; i < expectedSpans.Count; i++)
        {
            Microsoft.CodeAnalysis.Text.TextSpan expected = expectedSpans[i];
            Microsoft.CodeAnalysis.Text.TextSpan got = actual[i].Location.SourceSpan;
            if (expected != got)
            {
                string expectedText = source.Substring(expected.Start, expected.Length);
                string gotText = got.End <= source.Length ? source.Substring(got.Start, got.Length) : "<out of bounds>";
                throw new FerrousAssertionException(
                    $"Diagnostic '{diagnosticId}' #{i + 1} span mismatch: expected '{expectedText}' ({expected}) but got '{gotText}' ({got}).");
            }
        }

        return result;
    }

    private static (string Source, List<Microsoft.CodeAnalysis.Text.TextSpan> Spans) ParseMarkedSpans(string marked)
    {
        var sb = new StringBuilder(marked.Length);
        var spans = new List<Microsoft.CodeAnalysis.Text.TextSpan>();
        int i = 0;
        while (i < marked.Length)
        {
            if (i + 1 < marked.Length && marked[i] == '[' && marked[i + 1] == '|')
            {
                int start = sb.Length;
                i += 2;
                int closeIdx = marked.IndexOf("|]", i, StringComparison.Ordinal);
                if (closeIdx < 0)
                {
                    throw new ArgumentException("Unclosed '[|' span marker in marked source.", nameof(marked));
                }

                sb.Append(marked, i, closeIdx - i);
                spans.Add(new Microsoft.CodeAnalysis.Text.TextSpan(start, sb.Length - start));
                i = closeIdx + 2;
            }
            else
            {
                sb.Append(marked[i]);
                i++;
            }
        }

        return (sb.ToString(), spans);
    }

    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    private static CompileResult Compile(string source, CompileAssertOptions options)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, path: "Snippet.cs");
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "FerrousCompileAssertAssembly",
            syntaxTrees: [tree],
            references: BuildReferences(options),
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: options.AllowUnsafe,
                nullableContextOptions: NullableContextOptions.Enable));

        (compilation, ImmutableArray<string> generatedSources, ImmutableArray<Diagnostic> generatorDiagnostics) =
            RunGenerators(compilation, options);

        ImmutableArray<Diagnostic> allDiagnostics = RunAnalyzers(compilation, options);
        ImmutableArray<Diagnostic> combined = [.. generatorDiagnostics, .. allDiagnostics];
        return new CompileResult(combined, generatedSources);
    }

    private static (CSharpCompilation Compilation, ImmutableArray<string> GeneratedSources, ImmutableArray<Diagnostic> Diagnostics) RunGenerators(
        CSharpCompilation compilation,
        CompileAssertOptions options)
    {
        ImmutableArray<IIncrementalGenerator> generators = BuildGenerators(options);
        if (generators.Length == 0)
        {
            return (compilation, [], []);
        }

        GeneratorDriver driver = CSharpGeneratorDriver.Create([.. generators.Select(static g => g.AsSourceGenerator())]);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation updated, out ImmutableArray<Diagnostic> generatorDiagnostics);
        ImmutableArray<string> generatedSources = [.. driver.GetRunResult().GeneratedTrees.Select(static t => t.GetText().ToString())];
        return ((CSharpCompilation)updated, generatedSources, generatorDiagnostics);
    }

    private static ImmutableArray<Diagnostic> RunAnalyzers(CSharpCompilation compilation, CompileAssertOptions options)
    {
        ImmutableArray<DiagnosticAnalyzer> analyzers = BuildAnalyzers(options);
        if (analyzers.Length == 0)
        {
            return compilation.GetDiagnostics();
        }

        CompilationWithAnalyzers withAnalyzers = options.GlobalAnalyzerConfigOptions.Count > 0
            ? compilation.WithAnalyzers(
                analyzers,
                new AnalyzerOptions([], new DictionaryAnalyzerConfigOptionsProvider(options.GlobalAnalyzerConfigOptions)))
            : compilation.WithAnalyzers(analyzers);
        return withAnalyzers.GetAllDiagnosticsAsync().GetAwaiter().GetResult();
    }

    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    private static MetadataReference[] BuildReferences(CompileAssertOptions options)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refs = new List<MetadataReference>();

        static void AddIfPresent(string location, HashSet<string> seenSet, List<MetadataReference> list)
        {
            if (!string.IsNullOrEmpty(location) && seenSet.Add(location))
            {
                list.Add(MetadataReference.CreateFromFile(location));
            }
        }

        foreach (System.Reflection.Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!asm.IsDynamic)
            {
                AddIfPresent(asm.Location, seen, refs);
            }
        }

        AddIfPresent(typeof(MustUseAttribute).Assembly.Location, seen, refs);
        AddIfPresent(typeof(ScopeGuard).Assembly.Location, seen, refs);
        AddIfPresent(typeof(Result).Assembly.Location, seen, refs);
        AddIfPresent(typeof(Mutex<>).Assembly.Location, seen, refs);
        AddIfPresent(typeof(JsonSerializer).Assembly.Location, seen, refs);
        AddIfPresent(typeof(Console).Assembly.Location, seen, refs);

        refs.AddRange(options.AdditionalReferences);
        return [.. refs];
    }

    private static ImmutableArray<IIncrementalGenerator> BuildGenerators(CompileAssertOptions options)
    {
        var builder = ImmutableArray.CreateBuilder<IIncrementalGenerator>();
        if (options.EnableFerrousGenerators)
        {
            builder.AddRange(FerrousAnalyzerRegistry.CreateGenerators());
        }

        builder.AddRange(options.AdditionalGenerators);
        return builder.ToImmutable();
    }

    private static ImmutableArray<DiagnosticAnalyzer> BuildAnalyzers(CompileAssertOptions options)
    {
        var builder = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();
        if (options.EnableFerrousAnalyzers)
        {
            builder.AddRange(FerrousAnalyzerRegistry.CreateAnalyzers());
        }

        builder.AddRange(options.AdditionalAnalyzers);
        return builder.ToImmutable();
    }

    private static string FormatDiagnostics(ImmutableArray<Diagnostic> diagnostics)
    {
        var sb = new StringBuilder();
        foreach (Diagnostic diag in diagnostics)
        {
            FileLinePositionSpan span = diag.Location.GetLineSpan();
            int line = span.StartLinePosition.Line + 1;
            sb.Append("  [").Append(diag.Id).Append("] (").Append(diag.Severity)
                .Append(", line ").Append(line).Append("): ").AppendLine(diag.GetMessage(CultureInfo.InvariantCulture));
        }

        return sb.ToString().TrimEnd();
    }
}
