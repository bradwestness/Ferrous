using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ferrous.Testing;

/// <summary>
/// Configuration options for <see cref="CompileAssert"/> in-memory compilations.
/// </summary>
public sealed class CompileAssertOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether all built-in Ferrous Roslyn analyzers are enabled.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableFerrousAnalyzers { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Ferrous source generators (<c>[DiscriminatedUnion]</c>, <c>[Newtype]</c>) are enabled.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableFerrousGenerators { get; init; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether compiler and analyzer warnings should fail <see cref="CompileAssert.Succeeds"/>.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool TreatWarningsAsErrors { get; init; }

    /// <summary>
    /// Gets or sets a value indicating whether <c>unsafe</c> code blocks are permitted in the compilation.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool AllowUnsafe { get; init; }

    /// <summary>
    /// Gets or sets additional metadata references to include in the compilation.
    /// </summary>
    public ImmutableArray<MetadataReference> AdditionalReferences { get; init; } = [];

    /// <summary>
    /// Gets or sets additional Roslyn diagnostic analyzers to run during compilation.
    /// </summary>
    public ImmutableArray<DiagnosticAnalyzer> AdditionalAnalyzers { get; init; } = [];

    /// <summary>
    /// Gets or sets additional Roslyn incremental source generators to run during compilation.
    /// </summary>
    public ImmutableArray<IIncrementalGenerator> AdditionalGenerators { get; init; } = [];

    /// <summary>
    /// Gets or sets global analyzer config options (e.g., <c>build_property.IsAotCompatible</c>
    /// or <c>dotnet_diagnostic.FE0411.allow_commented</c>) supplied to analyzers during compilation.
    /// </summary>
    public ImmutableDictionary<string, string> GlobalAnalyzerConfigOptions { get; init; } =
        ImmutableDictionary<string, string>.Empty;
}

/// <summary>
/// Captures the diagnostics and generated source texts produced by <see cref="CompileAssert"/>.
/// </summary>
public sealed class CompileResult
{
    internal CompileResult(
        ImmutableArray<Diagnostic> diagnostics,
        ImmutableArray<string> generatedSources)
    {
        Diagnostics = diagnostics;
        GeneratedSources = generatedSources;
    }

    /// <summary>
    /// Gets all compiler and analyzer diagnostics emitted during compilation.
    /// </summary>
    public ImmutableArray<Diagnostic> Diagnostics { get; }

    /// <summary>
    /// Gets the generated source texts emitted by any source generators.
    /// </summary>
    public ImmutableArray<string> GeneratedSources { get; }
}

internal sealed class DictionaryAnalyzerConfigOptionsProvider(ImmutableDictionary<string, string> options)
    : AnalyzerConfigOptionsProvider
{
    private readonly DictionaryAnalyzerConfigOptions _options = new(options);

    public override AnalyzerConfigOptions GlobalOptions => _options;

    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _options;

    public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _options;

    private sealed class DictionaryAnalyzerConfigOptions(ImmutableDictionary<string, string> options)
        : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
        {
            return options.TryGetValue(key, out value);
        }
    }
}
