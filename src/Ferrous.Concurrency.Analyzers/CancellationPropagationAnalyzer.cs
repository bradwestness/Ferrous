using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0506</c>) flagging <c>await</c>ed calls inside <c>async</c>
/// methods that drop an in-scope <c>CancellationToken</c> parameter when the callee accepts one
/// (either via an omitted optional parameter or a sibling overload).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CancellationPropagationAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for dropping an in-scope <c>CancellationToken</c> on an awaited call.</summary>
    public const string DiagnosticId = FerrousDiagnostics.MissingCancellationPropagation;

    private const string HelpUri = "https://github.com/bradwestness/Ferrous/wiki/Concurrency-Analyzers";

    /// <summary>FE0506: CancellationToken in scope is not forwarded to an awaited call.</summary>
    public static readonly DiagnosticDescriptor DroppedCancellationTokenRule = new(
        id: DiagnosticId,
        title: "Forward CancellationToken to awaited async call",
        messageFormat: "awaited call '{0}()' does not forward in-scope CancellationToken '{1}'; help: pass '{1}' so cancellation propagates cleanly",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(DroppedCancellationTokenRule);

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
                if (op is IAwaitOperation awaitOp)
                {
                    CheckAwaitedCall(context, awaitOp, ctParam, ctType);
                }
            }
        }
    }

    private static void CheckAwaitedCall(
        OperationBlockAnalysisContext context,
        IAwaitOperation awaitOp,
        IParameterSymbol ctParam,
        INamedTypeSymbol ctType)
    {
        IInvocationOperation? inv = UnwrapAwaitedInvocation(awaitOp.Operation);
        if (inv is null)
        {
            return;
        }

        IMethodSymbol target = inv.TargetMethod;

        // Case 1: Target method already has a CancellationToken parameter — check if it was omitted (default value).
        IArgumentOperation? ctArg = inv.Arguments.FirstOrDefault(a =>
            a.Parameter is not null && SymbolEqualityComparer.Default.Equals(a.Parameter.Type, ctType));
        if (ctArg is not null)
        {
            if (ctArg.ArgumentKind == ArgumentKind.DefaultValue)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DroppedCancellationTokenRule,
                    inv.Syntax.GetLocation(),
                    target.Name,
                    ctParam.Name));
            }

            return;
        }

        // Case 2: Target method has a sibling overload with the same parameters plus a trailing CancellationToken.
        if (HasCancellationTokenOverload(target, ctType))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DroppedCancellationTokenRule,
                inv.Syntax.GetLocation(),
                target.Name,
                ctParam.Name));
        }
    }

    private static IInvocationOperation? UnwrapAwaitedInvocation(IOperation operation)
    {
        IOperation current = operation;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        if (current is IInvocationOperation inv)
        {
            // Unwrap ConfigureAwait(false)
            if (inv.TargetMethod.Name == "ConfigureAwait" && inv.Instance is not null)
            {
                return UnwrapAwaitedInvocation(inv.Instance);
            }

            return inv;
        }

        return null;
    }

    private static bool HasCancellationTokenOverload(IMethodSymbol method, INamedTypeSymbol ctType)
    {
        INamedTypeSymbol? containing = method.ContainingType;
        if (containing is null)
        {
            return false;
        }

        foreach (ISymbol member in containing.GetMembers(method.Name))
        {
            if (member is not IMethodSymbol candidate
                || candidate.IsStatic != method.IsStatic
                || candidate.Parameters.Length != method.Parameters.Length + 1)
            {
                continue;
            }

            if (!SymbolEqualityComparer.Default.Equals(candidate.Parameters[candidate.Parameters.Length - 1].Type, ctType))
            {
                continue;
            }

            bool prefixMatches = true;
            for (int i = 0; i < method.Parameters.Length; i++)
            {
                if (!SymbolEqualityComparer.Default.Equals(
                    candidate.Parameters[i].Type.OriginalDefinition,
                    method.Parameters[i].Type.OriginalDefinition))
                {
                    prefixMatches = false;
                    break;
                }
            }

            if (prefixMatches)
            {
                return true;
            }
        }

        return false;
    }
}
