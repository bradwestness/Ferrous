using System.Collections.Concurrent;
using System.Collections.Immutable;
using Ferrous.Pedantic.Checkers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Inter-procedural Roslyn diagnostic analyzer (<c>FE0421</c>–<c>FE0422</c>) that summarizes
/// same-compilation helper methods via operation blocks and flags transitive throws inside
/// <c>[NoThrow]</c>/<c>Result</c> methods and transitive heap allocations inside <c>[NoAlloc]</c> methods.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class InterproceduralContractAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for calling a throwing helper inside a <c>[NoThrow]</c> or <c>Result</c>-returning method.</summary>
    public const string ThrowingHelperCallDiagnosticId = FerrousDiagnostics.InterproceduralThrowInNoThrow;

    /// <summary>Diagnostic ID for calling an allocating helper inside a <c>[NoAlloc]</c> method.</summary>
    public const string AllocatingHelperCallDiagnosticId = FerrousDiagnostics.InterproceduralAllocInNoAlloc;

    private const int MaxCallDepth = 6;
    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor ThrowingHelperCallRule = new(
        id: ThrowingHelperCallDiagnosticId,
        title: "Calling throwing helper inside [NoThrow] or Result-returning method",
        messageFormat: "calling helper '{0}()' inside '{1}()' may throw transitively via '{2}'; help: return 'Result<T, TError>' along the chain or handle the failure without throwing",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri,
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    private static readonly DiagnosticDescriptor AllocatingHelperCallRule = new(
        id: AllocatingHelperCallDiagnosticId,
        title: "Calling allocating helper inside [NoAlloc] method",
        messageFormat: "calling helper '{0}()' inside [NoAlloc] member '{1}()' allocates on the heap transitively via '{2}' ({3}); help: make the call chain allocation-free or mark helpers [NoAlloc]",
        category: "Performance",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri,
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [
        ThrowingHelperCallRule,
        AllocatingHelperCallRule,
    ];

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
            Compilation compilation = compilationContext.Compilation;
            INamedTypeSymbol? noThrowAttr = compilation.GetTypeByMetadataName("Ferrous.NoThrowAttribute");
            INamedTypeSymbol? noAllocAttr = compilation.GetTypeByMetadataName("Ferrous.NoAllocAttribute");
            INamedTypeSymbol? resultType = compilation.GetTypeByMetadataName("Ferrous.Results.Result`2");

            var summaries = new ConcurrentDictionary<IMethodSymbol, MethodSummary>(SymbolEqualityComparer.Default);
            var callSites = new ConcurrentBag<CheckedCallSite>();

            compilationContext.RegisterOperationBlockAction(blockContext =>
            {
                if (blockContext.OwningSymbol is not IMethodSymbol owner)
                {
                    return;
                }

                bool checkThrow = PedanticSymbolHelpers.IsInNoThrowOrResultMethod(owner, noThrowAttr, resultType);
                bool checkAlloc = PedanticSymbolHelpers.IsInAttributeScope(owner, noAllocAttr, checkContainingType: false);
                bool suppressesDirectThrow = HasSuppressMessageForRule(owner, FerrousDiagnostics.ThrowInNoThrow);
                IMethodSymbol normalizedOwner = NormalizeMethod(owner);
                MethodSummary summary = SummarizeBlock(blockContext.OperationBlocks, normalizedOwner, checkThrow, checkAlloc, suppressesDirectThrow, callSites);
                summaries[normalizedOwner] = summary;
            });

            compilationContext.RegisterCompilationEndAction(endContext =>
            {
                ReportViolations(endContext, summaries, callSites);
            });
        });
    }

    private static MethodSummary SummarizeBlock(
        ImmutableArray<IOperation> blocks,
        IMethodSymbol owner,
        bool checkThrow,
        bool checkAlloc,
        bool suppressesDirectThrow,
        ConcurrentBag<CheckedCallSite> callSites)
    {
        Location? directThrowLocation = null;
        Location? directAllocLocation = null;
        string? directAllocReason = null;
        var throwCallees = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var allocCallees = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);

        if (NoAllocOperationDetector.TryDescribeAsyncMethodAllocation(owner, out string asyncAllocReason))
        {
            directAllocReason = asyncAllocReason;
            directAllocLocation = owner.Locations.Length > 0 ? owner.Locations[0] : Location.None;
        }

        foreach (IOperation block in blocks)
        {
            foreach (IOperation op in block.DescendantsAndSelf())
            {
                bool insideAnonymousFunction = IsInsideAnonymousFunction(op, block);
                if (directThrowLocation is null
                    && !suppressesDirectThrow
                    && !insideAnonymousFunction
                    && op is IThrowOperation
                    && !IsHandledByCatchAll(op, block))
                {
                    directThrowLocation = op.Syntax.GetLocation();
                }

                if (directAllocReason is null && NoAllocOperationDetector.TryDescribeAllocation(op, out string allocReason))
                {
                    directAllocReason = allocReason;
                    directAllocLocation = op.Syntax.GetLocation();
                }

                IMethodSymbol? calledMethod = ExtractCalledMethod(op);
                if (calledMethod is null)
                {
                    continue;
                }

                IMethodSymbol target = NormalizeMethod(calledMethod);
                if (target.DeclaringSyntaxReferences.Length > 0 && IsSameCompilationNonVirtual(target))
                {
                    bool isSelfCall = SymbolEqualityComparer.Default.Equals(target, owner);
                    bool isHandledThrow = insideAnonymousFunction || IsHandledByCatchAll(op, block);
                    bool isColdAllocSite = NoAllocOperationDetector.IsExemptColdCallee(target, op.Syntax.SyntaxTree)
                        || NoAllocOperationDetector.IsInsideExemptColdContext(op);

                    if (!isHandledThrow)
                    {
                        throwCallees.Add(target);
                    }

                    if (!isColdAllocSite)
                    {
                        allocCallees.Add(target);
                    }

                    bool recordThrow = checkThrow && !isHandledThrow;
                    bool recordAlloc = checkAlloc && !isColdAllocSite;
                    if (!isSelfCall && (recordThrow || recordAlloc))
                    {
                        callSites.Add(new CheckedCallSite(
                            owner,
                            target,
                            op.Syntax.GetLocation(),
                            recordThrow,
                            recordAlloc));
                    }
                }
            }
        }

        return new MethodSummary(
            directThrowLocation,
            directAllocLocation,
            directAllocReason,
            [.. throwCallees],
            [.. allocCallees]);
    }

    private static IMethodSymbol NormalizeMethod(IMethodSymbol method)
    {
        IMethodSymbol normalized = (method.ReducedFrom ?? method).OriginalDefinition;
        return normalized.PartialImplementationPart ?? normalized;
    }

    private static IMethodSymbol? ExtractCalledMethod(IOperation op)
    {
        return op switch
        {
            IInvocationOperation inv => inv.TargetMethod,
            IPropertyReferenceOperation propRef => propRef.Parent is ISimpleAssignmentOperation assign && assign.Target == propRef
                ? propRef.Property.SetMethod
                : propRef.Property.GetMethod,
            IObjectCreationOperation { Type.IsValueType: true, Constructor: { } ctor } => ctor,
            _ => null,
        };
    }

    private static bool IsInsideAnonymousFunction(IOperation op, IOperation blockRoot)
    {
        IOperation? current = op.Parent;
        while (current is not null && !ReferenceEquals(current, blockRoot))
        {
            if (current is IAnonymousFunctionOperation)
            {
                return true;
            }

            current = current.Parent;
        }

        return false;
    }

    private static bool IsHandledByCatchAll(IOperation op, IOperation blockRoot)
    {
        IOperation? child = op;
        IOperation? current = op.Parent;
        while (current is not null && !ReferenceEquals(current, blockRoot))
        {
            if (current is ITryOperation tryOp && ReferenceEquals(child, tryOp.Body))
            {
                foreach (ICatchClauseOperation catchClause in tryOp.Catches)
                {
                    if (catchClause.Filter is null
                        && (catchClause.ExceptionType is null
                            || (catchClause.ExceptionType is INamedTypeSymbol exType
                                && PedanticSymbolHelpers.GetFullMetadataName(exType) == "System.Exception")))
                    {
                        return true;
                    }
                }
            }

            child = current;
            current = current.Parent;
        }

        return false;
    }

    private static bool IsSameCompilationNonVirtual(IMethodSymbol method)
    {
        if (method.IsAbstract)
        {
            return false;
        }

        if (method.IsVirtual || method.IsOverride)
        {
            return method.IsSealed || (method.ContainingType?.IsSealed ?? false);
        }

        return true;
    }

    private static bool HasSuppressMessageForRule(IMethodSymbol method, string ruleId)
    {
        foreach (AttributeData attr in method.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SuppressMessageAttribute"
                && attr.ConstructorArguments.Length >= 2
                && attr.ConstructorArguments[1].Value is string checkId
                && checkId.StartsWith(ruleId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void ReportViolations(
        CompilationAnalysisContext context,
        ConcurrentDictionary<IMethodSymbol, MethodSummary> summaries,
        ConcurrentBag<CheckedCallSite> callSites)
    {
        foreach (CheckedCallSite site in callSites)
        {
            if (site.CheckThrow
                && TryFindEffectChain(site.CallerSymbol, site.Callee, summaries, isAlloc: false, out EffectChain throwChain))
            {
                Location[] extra = throwChain.LeafLocation != Location.None ? [throwChain.LeafLocation] : [];
                context.ReportDiagnostic(Diagnostic.Create(
                    ThrowingHelperCallRule,
                    site.Location,
                    extra,
                    site.Callee.Name,
                    site.CallerSymbol.Name,
                    throwChain.ChainDisplay));
            }

            if (site.CheckAlloc
                && TryFindEffectChain(site.CallerSymbol, site.Callee, summaries, isAlloc: true, out EffectChain allocChain))
            {
                Location[] extra = allocChain.LeafLocation != Location.None ? [allocChain.LeafLocation] : [];
                context.ReportDiagnostic(Diagnostic.Create(
                    AllocatingHelperCallRule,
                    site.Location,
                    extra,
                    site.Callee.Name,
                    site.CallerSymbol.Name,
                    allocChain.ChainDisplay,
                    allocChain.Reason));
            }
        }
    }

    private static bool TryFindEffectChain(
        IMethodSymbol callerSymbol,
        IMethodSymbol startCallee,
        ConcurrentDictionary<IMethodSymbol, MethodSummary> summaries,
        bool isAlloc,
        out EffectChain result)
    {
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { callerSymbol, startCallee };
        var queue = new Queue<(IMethodSymbol Method, List<string> Path, int Depth)>();
        queue.Enqueue((startCallee, [$"{callerSymbol.Name}()", $"{startCallee.Name}()"], 0));

        while (queue.Count > 0)
        {
            (IMethodSymbol current, List<string> path, int depth) = queue.Dequeue();
            if (!summaries.TryGetValue(current, out MethodSummary? summary))
            {
                continue;
            }

            if (!isAlloc && summary.DirectThrowLocation is { } throwLoc)
            {
                result = new EffectChain(string.Join(" -> ", path), throwLoc, "throw");
                return true;
            }

            if (isAlloc && summary.DirectAllocReason is { } allocReason)
            {
                Location allocLoc = summary.DirectAllocLocation ?? Location.None;
                result = new EffectChain(string.Join(" -> ", path), allocLoc, allocReason);
                return true;
            }

            if (depth >= MaxCallDepth)
            {
                continue;
            }

            ImmutableArray<IMethodSymbol> nextCallees = isAlloc ? summary.AllocCallees : summary.ThrowCallees;
            foreach (IMethodSymbol callee in nextCallees)
            {
                if (visited.Add(callee))
                {
                    var nextPath = new List<string>(path.Count + 1);
                    nextPath.AddRange(path);
                    nextPath.Add($"{callee.Name}()");
                    queue.Enqueue((callee, nextPath, depth + 1));
                }
            }
        }

        result = default;
        return false;
    }

    private readonly struct EffectChain(string chainDisplay, Location leafLocation, string reason)
    {
        public string ChainDisplay { get; } = chainDisplay;

        public Location LeafLocation { get; } = leafLocation;

        public string Reason { get; } = reason;
    }

    private sealed class MethodSummary
    {
        public MethodSummary(
            Location? directThrowLocation,
            Location? directAllocLocation,
            string? directAllocReason,
            ImmutableArray<IMethodSymbol> throwCallees,
            ImmutableArray<IMethodSymbol> allocCallees)
        {
            DirectThrowLocation = directThrowLocation;
            DirectAllocLocation = directAllocLocation;
            DirectAllocReason = directAllocReason;
            ThrowCallees = throwCallees;
            AllocCallees = allocCallees;
        }

        public Location? DirectThrowLocation { get; }

        public Location? DirectAllocLocation { get; }

        public string? DirectAllocReason { get; }

        public ImmutableArray<IMethodSymbol> ThrowCallees { get; }

        public ImmutableArray<IMethodSymbol> AllocCallees { get; }
    }

    private readonly struct CheckedCallSite
    {
        public CheckedCallSite(IMethodSymbol callerSymbol, IMethodSymbol callee, Location location, bool checkThrow, bool checkAlloc)
        {
            CallerSymbol = callerSymbol;
            Callee = callee;
            Location = location;
            CheckThrow = checkThrow;
            CheckAlloc = checkAlloc;
        }

        public IMethodSymbol CallerSymbol { get; }

        public IMethodSymbol Callee { get; }

        public Location Location { get; }

        public bool CheckThrow { get; }

        public bool CheckAlloc { get; }
    }
}
