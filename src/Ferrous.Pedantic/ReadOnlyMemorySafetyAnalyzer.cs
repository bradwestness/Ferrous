using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0440</c>) flagging <c>MemoryMarshal</c> escape hatches
/// that break <c>ReadOnlySpan&lt;T&gt;</c> / <c>ReadOnlyMemory&lt;T&gt;</c> immutability
/// (equivalent to Rust's UB cast from <c>&amp;[T]</c> to <c>&amp;mut [T]</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ReadOnlyMemorySafetyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for breaking <c>ReadOnlySpan</c>/<c>ReadOnlyMemory</c> immutability via <c>MemoryMarshal</c>.</summary>
    public const string DiagnosticId = FerrousDiagnostics.ReadOnlyMemoryMutation;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor ReadOnlyMutationEscapeRule = new(
        id: DiagnosticId,
        title: "Avoid breaking ReadOnlySpan/ReadOnlyMemory immutability via MemoryMarshal",
        messageFormat: "'{0}' breaks read-only immutability on '{1}' (can even mutate interned strings or shared buffers); help: copy into a mutable buffer or accept 'Memory<T>'/'Span<T>' instead",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [ReadOnlyMutationEscapeRule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        var inv = (IInvocationOperation)context.Operation;
        IMethodSymbol method = inv.TargetMethod;
        string? containingType = method.ContainingType?.ToDisplayString();

        // Pattern 1: MemoryMarshal.AsMemory(readOnlyMemory)
        if (containingType == "System.Runtime.InteropServices.MemoryMarshal"
            && method.Name == "AsMemory"
            && inv.Arguments.Length == 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ReadOnlyMutationEscapeRule,
                inv.Syntax.GetLocation(),
                "MemoryMarshal.AsMemory()",
                inv.Arguments[0].Value.Syntax.ToString()));
            return;
        }

        // Pattern 2: MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(readOnlySpan), ...)
        if (containingType == "System.Runtime.InteropServices.MemoryMarshal"
            && method.Name == "CreateSpan"
            && inv.Arguments.Length >= 1
            && IsReadOnlyGetReference(inv.Arguments[0].Value, out string? roSource))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ReadOnlyMutationEscapeRule,
                inv.Syntax.GetLocation(),
                "MemoryMarshal.CreateSpan(MemoryMarshal.GetReference(...))",
                roSource!));
            return;
        }

        // Pattern 3: Unsafe.AsRef(in MemoryMarshal.GetReference(readOnlySpan))
        if (containingType == "System.Runtime.CompilerServices.Unsafe"
            && method.Name == "AsRef"
            && inv.Arguments.Length == 1
            && IsReadOnlyGetReference(inv.Arguments[0].Value, out string? roRefSource))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ReadOnlyMutationEscapeRule,
                inv.Syntax.GetLocation(),
                "Unsafe.AsRef(MemoryMarshal.GetReference(...))",
                roRefSource!));
        }
    }

    private static bool IsReadOnlyGetReference(IOperation op, out string? sourceText)
    {
        IOperation current = op;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        if (current is IInvocationOperation getRef
            && getRef.TargetMethod.ContainingType?.ToDisplayString() == "System.Runtime.InteropServices.MemoryMarshal"
            && getRef.TargetMethod.Name is "GetReference" or "GetArrayDataReference"
            && getRef.Arguments.Length == 1
            && getRef.Arguments[0].Value.Type?.OriginalDefinition?.ToDisplayString() == "System.ReadOnlySpan<T>")
        {
            sourceText = getRef.Arguments[0].Value.Syntax.ToString();
            return true;
        }

        sourceText = null;
        return false;
    }
}
