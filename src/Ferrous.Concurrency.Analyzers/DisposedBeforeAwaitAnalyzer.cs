using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0504</c>) detecting <c>using</c> / <c>await using</c>
/// resources passed into an unawaited <c>Task</c>/<c>ValueTask</c> returned from a non-<c>async</c>
/// method, where the resource is disposed before the returned task completes (Rust lifetime <c>E0597</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DisposedBeforeAwaitAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for returning an unawaited task that borrows a <c>using</c>-disposed resource.</summary>
    public const string DiagnosticId = FerrousDiagnostics.DisposedBeforeAwait;

    private const string HelpUri = "https://github.com/bradwestness/Ferrous/wiki/Concurrency-Analyzers";

    /// <summary>FE0504: Resource disposed before returned unawaited Task/ValueTask completes.</summary>
    public static readonly DiagnosticDescriptor DisposedBeforeAwaitRule = new(
        id: DiagnosticId,
        title: "Resource disposed before returned task completes",
        messageFormat: "resource '{0}' is disposed when '{1}()' returns before the returned '{2}' completes; help: mark '{1}()' as 'async' and 'await' the task so '{0}' stays alive until completion",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(DisposedBeforeAwaitRule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterOperationBlockAction(AnalyzeOperationBlock);
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context)
    {
        if (context.OwningSymbol is not IMethodSymbol method)
        {
            return;
        }

        foreach (IOperation block in context.OperationBlocks)
        {
            var usingScopes = new Dictionary<ILocalSymbol, UsingScopeInfo>(SymbolEqualityComparer.Default);
            CollectUsingScopes(block, usingScopes);
            if (usingScopes.Count == 0)
            {
                continue;
            }

            foreach (IOperation op in block.DescendantsAndSelf())
            {
                if (op is IReturnOperation { ReturnedValue: not null } ret)
                {
                    IMethodSymbol enclosing = GetEnclosingCallable(ret, method);
                    if (!enclosing.IsAsync && IsTaskLike(enclosing.ReturnType))
                    {
                        CheckReturnOperation(context, enclosing, ret, usingScopes);
                    }
                }
            }
        }
    }

    private static IMethodSymbol GetEnclosingCallable(IOperation operation, IMethodSymbol outerMethod)
    {
        for (IOperation? current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation anon)
            {
                return anon.Symbol;
            }

            if (current is ILocalFunctionOperation localFunc)
            {
                return localFunc.Symbol;
            }
        }

        return outerMethod;
    }

    private static void CollectUsingScopes(IOperation root, Dictionary<ILocalSymbol, UsingScopeInfo> usingScopes)
    {
        foreach (IOperation op in root.DescendantsAndSelf())
        {
            if (op is IUsingDeclarationOperation usingDecl)
            {
                IOperation? scopeOwner = usingDecl.Parent;
                foreach (IVariableDeclaratorOperation decl in usingDecl.DeclarationGroup.Declarations.SelectMany(static d => d.Declarators))
                {
                    usingScopes[decl.Symbol] = new UsingScopeInfo(scopeOwner, decl.Syntax.GetLocation());
                }
            }
            else if (op is IUsingOperation usingOp)
            {
                if (usingOp.Resources is IVariableDeclarationGroupOperation group)
                {
                    foreach (IVariableDeclaratorOperation decl in group.Declarations.SelectMany(static d => d.Declarators))
                    {
                        usingScopes[decl.Symbol] = new UsingScopeInfo(usingOp.Body, decl.Syntax.GetLocation());
                    }
                }
                else if (usingOp.Resources is ILocalReferenceOperation localRef)
                {
                    usingScopes[localRef.Local] = new UsingScopeInfo(usingOp.Body, localRef.Syntax.GetLocation());
                }
            }
        }
    }

    private static void CheckReturnOperation(
        OperationBlockAnalysisContext context,
        IMethodSymbol method,
        IReturnOperation ret,
        Dictionary<ILocalSymbol, UsingScopeInfo> usingScopes)
    {
        IOperation returned = UnwrapConversions(ret.ReturnedValue!);
        if (IsCompletedTaskFactory(returned))
        {
            return;
        }

        var reported = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        foreach (IOperation desc in returned.DescendantsAndSelf())
        {
            if (desc is ILocalReferenceOperation localRef
                && usingScopes.TryGetValue(localRef.Local, out UsingScopeInfo scopeInfo)
                && IsEnclosedBy(ret, scopeInfo.ScopeOperation)
                && reported.Add(localRef.Local))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DisposedBeforeAwaitRule,
                    ret.ReturnedValue!.Syntax.GetLocation(),
                    additionalLocations: [scopeInfo.DeclarationLocation],
                    localRef.Local.Name,
                    method.Name,
                    method.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
            }
        }
    }

    private static bool IsEnclosedBy(IOperation operation, IOperation? scopeOperation)
    {
        if (scopeOperation is null)
        {
            return false;
        }

        for (IOperation? current = operation; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, scopeOperation))
            {
                return true;
            }

            if (current is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsCompletedTaskFactory(IOperation operation)
    {
        if (operation is IPropertyReferenceOperation prop)
        {
            string? typeName = prop.Property.ContainingType?.ToDisplayString();
            return (typeName is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask")
                && prop.Property.Name == "CompletedTask";
        }

        if (operation is IInvocationOperation inv)
        {
            string? typeName = inv.TargetMethod.ContainingType?.ToDisplayString();
            return (typeName is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask")
                && inv.TargetMethod.Name is "FromResult" or "FromException" or "FromCanceled";
        }

        return false;
    }

    private static bool IsTaskLike(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        string metadataName = ConcurrencyTypeInspector.GetFullMetadataName(named.OriginalDefinition);
        return metadataName is
            "System.Threading.Tasks.Task" or
            "System.Threading.Tasks.Task`1" or
            "System.Threading.Tasks.ValueTask" or
            "System.Threading.Tasks.ValueTask`1";
    }

    private static IOperation UnwrapConversions(IOperation operation)
    {
        IOperation current = operation;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current;
    }

    private readonly struct UsingScopeInfo(IOperation? scopeOperation, Location declarationLocation)
    {
        public IOperation? ScopeOperation { get; } = scopeOperation;

        public Location DeclarationLocation { get; } = declarationLocation;
    }
}
