using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0446</c>) flagging reflection-based
/// <c>System.Text.Json.JsonSerializer</c> calls that omit a source-generated
/// <c>JsonTypeInfo</c> / <c>JsonTypeInfo&lt;T&gt;</c> or <c>JsonSerializerContext</c>
/// (inspired by Rust's compile-time <c>serde</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AotJsonSerializationAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for reflection-based <c>JsonSerializer</c> calls.</summary>
    public const string DiagnosticId = FerrousDiagnostics.ReflectionJsonSerialization;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly HashSet<string> SerializationMethods =
    [
        "Serialize",
        "SerializeAsync",
        "SerializeToUtf8Bytes",
        "SerializeToElement",
        "SerializeToNode",
        "SerializeToDocument",
        "Deserialize",
        "DeserializeAsync",
        "DeserializeAsyncEnumerable",
    ];

    private static readonly DiagnosticDescriptor AotJsonRule = new(
        id: DiagnosticId,
        title: "Reflection-based JsonSerializer call is not NativeAOT-safe",
        messageFormat: "reflection-based 'JsonSerializer.{0}()' relies on runtime reflection and is unsafe under NativeAOT/trimming; help: pass a source-generated 'JsonTypeInfo<T>' or 'JsonSerializerContext' (annotated with '[JsonSerializable]')",
        category: "AOT",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [AotJsonRule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            if (!IsAotOrTrimIntentEnabled(compilationContext.Options.AnalyzerConfigOptionsProvider.GlobalOptions))
            {
                return;
            }

            INamedTypeSymbol? jsonSerializer = compilationContext.Compilation.GetTypeByMetadataName("System.Text.Json.JsonSerializer");
            if (jsonSerializer is null)
            {
                return;
            }

            INamedTypeSymbol? jsonTypeInfo = compilationContext.Compilation.GetTypeByMetadataName("System.Text.Json.Serialization.Metadata.JsonTypeInfo");
            INamedTypeSymbol? jsonTypeInfoT = compilationContext.Compilation.GetTypeByMetadataName("System.Text.Json.Serialization.Metadata.JsonTypeInfo`1");
            INamedTypeSymbol? jsonContext = compilationContext.Compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonSerializerContext");

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeInvocation(opContext, jsonSerializer, jsonTypeInfo, jsonTypeInfoT, jsonContext),
                OperationKind.Invocation);
        });
    }

    private static bool IsAotOrTrimIntentEnabled(AnalyzerConfigOptions globalOptions)
    {
        return IsBuildPropertyTrue(globalOptions, "build_property.IsAotCompatible")
            || IsBuildPropertyTrue(globalOptions, "build_property.PublishAot")
            || IsBuildPropertyTrue(globalOptions, "build_property.IsTrimmable")
            || IsBuildPropertyTrue(globalOptions, "build_property.EnableTrimAnalyzer")
            || IsBuildPropertyTrue(globalOptions, "build_property.EnableAotAnalyzer")
            || IsBuildPropertyTrue(globalOptions, "build_property.FerrousPedantic");
    }

    private static bool IsBuildPropertyTrue(AnalyzerConfigOptions options, string key)
    {
        return options.TryGetValue(key, out string? value)
            && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static void AnalyzeInvocation(
        OperationAnalysisContext context,
        INamedTypeSymbol jsonSerializer,
        INamedTypeSymbol? jsonTypeInfo,
        INamedTypeSymbol? jsonTypeInfoT,
        INamedTypeSymbol? jsonContext)
    {
        var inv = (IInvocationOperation)context.Operation;
        IMethodSymbol method = inv.TargetMethod;
        if (!SymbolEqualityComparer.Default.Equals(method.ContainingType, jsonSerializer)
            || !SerializationMethods.Contains(method.Name))
        {
            return;
        }

        foreach (IParameterSymbol param in method.OriginalDefinition.Parameters)
        {
            if (IsSourceGeneratedMetadata(param.Type, jsonTypeInfo, jsonTypeInfoT, jsonContext))
            {
                return;
            }
        }

        context.ReportDiagnostic(Diagnostic.Create(
            AotJsonRule,
            inv.Syntax.GetLocation(),
            method.Name));
    }

    private static bool IsSourceGeneratedMetadata(
        ITypeSymbol type,
        INamedTypeSymbol? jsonTypeInfo,
        INamedTypeSymbol? jsonTypeInfoT,
        INamedTypeSymbol? jsonContext)
    {
        ITypeSymbol? current = type;
        while (current is not null)
        {
            ITypeSymbol orig = current.OriginalDefinition;
            if ((jsonTypeInfo is not null && SymbolEqualityComparer.Default.Equals(orig, jsonTypeInfo))
                || (jsonTypeInfoT is not null && SymbolEqualityComparer.Default.Equals(orig, jsonTypeInfoT))
                || (jsonContext is not null && SymbolEqualityComparer.Default.Equals(orig, jsonContext)))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }
}
