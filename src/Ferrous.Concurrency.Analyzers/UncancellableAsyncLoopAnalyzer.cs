using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0508</c>) flagging <c>while (true)</c> / <c>for (;;)</c>
/// async loops inside methods that have a <c>CancellationToken</c> in scope when the loop
/// contains <c>await</c> points but never checks or forwards the token.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UncancellableAsyncLoopAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for an uncancellable infinite async loop.</summary>
    public const string DiagnosticId = FerrousDiagnostics.UncancellableAsyncLoop;

    private const string HelpUri = "https://github.com/bradwestness/Ferrous/wiki/Concurrency-Analyzers";

    /// <summary>FE0508: Infinite async loop ignores in-scope CancellationToken.</summary>
    public static readonly DiagnosticDescriptor UncancellableLoopRule = new(
        id: DiagnosticId,
        title: "Infinite async loop does not observe CancellationToken",
        messageFormat: "infinite async loop ignores in-scope CancellationToken '{0}'; help: check '!{0}.IsCancellationRequested' in the loop condition or call '{0}.ThrowIfCancellationRequested()'",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(UncancellableLoopRule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            INamedTypeSymbol? ctType = compilationContext.Compilation
                .GetTypeByMetadataName("System.Threading.CancellationToken");
            if (ctType is null)
            {
                return;
            }

            compilationContext.RegisterOperationBlockAction(
                blockContext => AnalyzeOperationBlock(blockContext, ctType));
        });
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context, INamedTypeSymbol ctType)
    {
        if (context.OwningSymbol is not IMethodSymbol { IsAsync: true } method)
        {
            return;
        }

        IParameterSymbol? ctParam = method.Parameters.FirstOrDefault(p =>
            SymbolEqualityComparer.Default.Equals(p.Type, ctType));
        if (ctParam is null)
        {
            return;
        }

        foreach (IOperation block in context.OperationBlocks)
        {
            foreach (IOperation op in block.DescendantsAndSelf())
            {
                if (IsInfiniteLoop(op, out IOperation? body)
                    && body is not null
                    && ContainsAwait(body)
                    && !ReferencesParameter(body, ctParam))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        UncancellableLoopRule,
                        op.Syntax.GetLocation(),
                        ctParam.Name));
                }
            }
        }
    }

    private static bool IsInfiniteLoop(IOperation op, out IOperation? body)
    {
        if (op is IWhileLoopOperation whileLoop
            && (whileLoop.Condition is null || whileLoop.Condition.ConstantValue is { HasValue: true, Value: true }))
        {
            body = whileLoop.Body;
            return true;
        }

        if (op is IForLoopOperation forLoop
            && (forLoop.Condition is null || forLoop.Condition.ConstantValue is { HasValue: true, Value: true }))
        {
            body = forLoop.Body;
            return true;
        }

        body = null;
        return false;
    }

    private static bool ContainsAwait(IOperation body)
    {
        foreach (IOperation op in body.DescendantsAndSelf())
        {
            if (op is IAwaitOperation)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ReferencesParameter(IOperation body, IParameterSymbol param)
    {
        foreach (IOperation op in body.DescendantsAndSelf())
        {
            if (op is IParameterReferenceOperation paramRef
                && SymbolEqualityComparer.Default.Equals(paramRef.Parameter, param))
            {
                return true;
            }
        }

        return false;
    }
}
