using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0204</c>) enforcing Rust <c>E0502</c>-style aliasing safety
/// for collections: flags mutating a collection while a <c>CollectionsMarshal.AsSpan</c> /
/// <c>GetValueRefOrNullRef</c> borrow or a <c>foreach</c> enumerator is still live.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CollectionMutationAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for mutating a collection while a span, ref, or enumerator borrow is live.</summary>
    public const string DiagnosticId = FerrousDiagnostics.CollectionMutatedWhileBorrowed;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Ownership-Analyzer";

    private static readonly DiagnosticDescriptor CollectionMutationRule = new(
        id: DiagnosticId,
        title: "Cannot mutate collection while borrowed",
        messageFormat: "cannot mutate collection '{0}' via '{1}' while {2} '{3}' is still live; help: finish reading '{3}' before mutating '{0}', or iterate over a snapshot",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Mutating a collection while a CollectionsMarshal span/ref or foreach enumerator is live invalidates the borrow or throws at runtime.",
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CollectionMutationRule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterOperationAction(AnalyzeForEachLoop, OperationKind.Loop);
        context.RegisterOperationBlockAction(
            blockContext => CollectionsMarshalBorrowAnalyzer.AnalyzeOperationBlock(blockContext, CollectionMutationRule));
    }

    private static void AnalyzeForEachLoop(OperationAnalysisContext context)
    {
        if (context.Operation is not IForEachLoopOperation forEach)
        {
            return;
        }

        ISymbol? collectionSymbol = CollectionMutationHelpers.ExtractCollectionSymbol(forEach.Collection);
        if (collectionSymbol is null)
        {
            return;
        }

        WalkForEachBody(forEach.Body, collectionSymbol, forEach.Collection, forEach.Syntax.GetLocation(), context);
    }

    private static void WalkForEachBody(
        IOperation operation,
        ISymbol collectionSymbol,
        IOperation collectionOp,
        Location loopLocation,
        OperationAnalysisContext context)
    {
        if (operation is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return;
        }

        if (CollectionMutationHelpers.TryGetCollectionMutation(operation, out ISymbol? target, out IOperation? targetOp, out string? mutationName)
            && SymbolEqualityComparer.Default.Equals(target, collectionSymbol)
            && CollectionMutationHelpers.HaveMatchingReceiver(collectionOp, targetOp)
            && !IsSafeForEachMutation(operation, collectionOp.Type)
            && !IsFollowedByExitStatement(operation))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                CollectionMutationRule,
                operation.Syntax.GetLocation(),
                additionalLocations: [loopLocation],
                collectionSymbol.Name,
                mutationName!,
                "foreach enumerator over",
                collectionSymbol.Name));
            return;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            WalkForEachBody(child, collectionSymbol, collectionOp, loopLocation, context);
        }
    }

    private static bool IsSafeForEachMutation(IOperation operation, ITypeSymbol? collectionType)
    {
        if (collectionType is not INamedTypeSymbol named)
        {
            return false;
        }

        string? ns = named.ContainingNamespace?.ToDisplayString();
        if (ns is "System.Collections.Concurrent" or "System.Collections.Immutable")
        {
            return true;
        }

        if (operation is IInvocationOperation { TargetMethod.Name: "Remove" }
            && ns == "System.Collections.Generic"
            && ((named.Name == "Dictionary" && named.Arity == 2)
                || (named.Name == "HashSet" && named.Arity == 1)))
        {
            return true;
        }

        return false;
    }

    private static bool IsFollowedByExitStatement(IOperation mutationOp)
    {
        IOperation? stmt = mutationOp;
        while (stmt is not null && stmt.Parent is not IBlockOperation)
        {
            stmt = stmt.Parent;
        }

        if (stmt?.Parent is not IBlockOperation block)
        {
            return false;
        }

        for (int i = 0; i < block.Operations.Length - 1; i++)
        {
            if (ReferenceEquals(block.Operations[i], stmt))
            {
                for (int j = i + 1; j < block.Operations.Length; j++)
                {
                    if (block.Operations[j] is IBranchOperation { BranchKind: BranchKind.Break }
                        or IReturnOperation
                        or IThrowOperation)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        return false;
    }
}
