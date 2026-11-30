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
