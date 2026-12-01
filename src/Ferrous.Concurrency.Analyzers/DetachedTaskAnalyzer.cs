using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0503</c>) that flags detached <c>Task.Run(...)</c> calls
/// inside methods that already have a <c>TaskScope</c> in scope, encouraging structured concurrency
/// via <c>scope.Spawn(...)</c>.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DetachedTaskAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for detached <c>Task.Run(...)</c> when a <c>TaskScope</c> is in scope.</summary>
    public const string DetachedTaskInScopeDiagnosticId = FerrousDiagnostics.DetachedTaskInScope;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Concurrency-Analyzers";

    private static readonly DiagnosticDescriptor DetachedTaskInScopeRule = new(
        id: DetachedTaskInScopeDiagnosticId,
        title: "Avoid detached Task.Run inside a TaskScope",
        messageFormat: "detached 'Task.Run(...)' bypasses active TaskScope '{0}'; help: use '{0}.Spawn(...)' so the child task cannot leak past the scope boundary",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [DetachedTaskInScopeRule];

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
            INamedTypeSymbol? taskScopeType = compilationContext.Compilation
                .GetTypeByMetadataName("Ferrous.Concurrency.TaskScope");
            if (taskScopeType is null)
            {
                return;
            }

            compilationContext.RegisterOperationBlockAction(blockContext =>
            {
                string? scopeName = FindTaskScopeInBlock(blockContext.OwningSymbol, blockContext.OperationBlocks, taskScopeType);
                if (scopeName is null)
                {
                    return;
                }

                foreach (IOperation block in blockContext.OperationBlocks)
                {
                    foreach (IOperation op in block.DescendantsAndSelf())
                    {
                        if (op is IInvocationOperation inv
                            && inv.TargetMethod.Name == "Run"
                            && inv.TargetMethod.ContainingType?.ToDisplayString() == "System.Threading.Tasks.Task")
                        {
                            blockContext.ReportDiagnostic(Diagnostic.Create(
                                DetachedTaskInScopeRule,
                                inv.Syntax.GetLocation(),
                                scopeName));
                        }
                    }
                }
            });
        });
    }

    private static string? FindTaskScopeInBlock(
        ISymbol owningSymbol,
        ImmutableArray<IOperation> blocks,
        INamedTypeSymbol taskScopeType)
    {
        if (owningSymbol is IMethodSymbol method)
        {
            foreach (IParameterSymbol param in method.Parameters)
            {
                if (SymbolEqualityComparer.Default.Equals(param.Type, taskScopeType))
                {
                    return param.Name;
                }
            }
        }

        foreach (IOperation block in blocks)
        {
            foreach (IOperation op in block.DescendantsAndSelf())
            {
                if (op is IVariableDeclaratorOperation decl
                    && SymbolEqualityComparer.Default.Equals(decl.Symbol.Type, taskScopeType))
                {
                    return decl.Symbol.Name;
                }

                if (op is IAnonymousFunctionOperation anon)
                {
                    foreach (IParameterSymbol p in anon.Symbol.Parameters)
                    {
                        if (SymbolEqualityComparer.Default.Equals(p.Type, taskScopeType))
                        {
                            return p.Name;
                        }
                    }
                }
            }
        }

        return null;
    }
}
