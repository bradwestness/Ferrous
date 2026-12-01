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
        messageFormat: "calling helper '{0}()' inside '{1}()' may throw transitively; help: return 'Result<T, TError>' from '{0}()' or handle the failure without throwing",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri,
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    private static readonly DiagnosticDescriptor AllocatingHelperCallRule = new(
        id: AllocatingHelperCallDiagnosticId,
        title: "Calling allocating helper inside [NoAlloc] method",
        messageFormat: "calling helper '{0}()' inside [NoAlloc] member '{1}()' allocates on the heap transitively; help: make '{0}()' allocation-free or mark it [NoAlloc]",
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
                MethodSummary summary = SummarizeBlock(blockContext.OperationBlocks, owner, checkThrow, checkAlloc, suppressesDirectThrow, callSites);
                summaries[owner.OriginalDefinition] = summary;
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
        bool throwsDirectly = false;
        bool allocatesDirectly = false;
        var callees = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);

        foreach (IOperation block in blocks)
        {
            foreach (IOperation op in block.DescendantsAndSelf())
            {
                switch (op)
                {
                    case IThrowOperation when !suppressesDirectThrow:
                        throwsDirectly = true;
                        break;

                    case IArrayCreationOperation:
                        allocatesDirectly = true;
                        break;

                    case IObjectCreationOperation creation
                        when creation.Parent is not IAttributeOperation && creation.Type is { IsReferenceType: true }:
                        allocatesDirectly = true;
                        break;

                    case IConversionOperation conv when conv.GetConversion().IsBoxing:
                        allocatesDirectly = true;
                        break;

                    case IInvocationOperation inv:
                        IMethodSymbol target = inv.TargetMethod.OriginalDefinition;
                        if (target.DeclaringSyntaxReferences.Length > 0 && IsSameCompilationNonVirtual(target))
                        {
                            callees.Add(target);
                            if (checkThrow || checkAlloc)
                            {
                                callSites.Add(new CheckedCallSite(
                                    owner.Name,
                                    target,
                                    inv.Syntax.GetLocation(),
                                    checkThrow,
                                    checkAlloc));
                            }
                        }

                        break;
                }
            }
        }

        return new MethodSummary(throwsDirectly, allocatesDirectly, [.. callees]);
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
                && HasEffectTransitively(site.Callee, summaries, static s => s.ThrowsDirectly, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default), 0))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ThrowingHelperCallRule,
                    site.Location,
                    site.Callee.Name,
                    site.CallerName));
            }

            if (site.CheckAlloc
                && HasEffectTransitively(site.Callee, summaries, static s => s.AllocatesDirectly, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default), 0))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    AllocatingHelperCallRule,
                    site.Location,
                    site.Callee.Name,
                    site.CallerName));
            }
        }
    }

    private static bool HasEffectTransitively(
        IMethodSymbol method,
        ConcurrentDictionary<IMethodSymbol, MethodSummary> summaries,
        Func<MethodSummary, bool> predicate,
        HashSet<IMethodSymbol> visited,
        int depth)
    {
        if (depth > MaxCallDepth || !visited.Add(method))
        {
            return false;
        }

        if (!summaries.TryGetValue(method, out MethodSummary? summary))
        {
            return false;
        }

        if (predicate(summary))
        {
            return true;
        }

        foreach (IMethodSymbol callee in summary.Callees)
        {
            if (HasEffectTransitively(callee, summaries, predicate, visited, depth + 1))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class MethodSummary
    {
        public MethodSummary(bool throwsDirectly, bool allocatesDirectly, ImmutableArray<IMethodSymbol> callees)
        {
            ThrowsDirectly = throwsDirectly;
            AllocatesDirectly = allocatesDirectly;
            Callees = callees;
        }

        public bool ThrowsDirectly { get; }

        public bool AllocatesDirectly { get; }

        public ImmutableArray<IMethodSymbol> Callees { get; }
    }

    private readonly struct CheckedCallSite
    {
        public CheckedCallSite(string callerName, IMethodSymbol callee, Location location, bool checkThrow, bool checkAlloc)
        {
            CallerName = callerName;
            Callee = callee;
            Location = location;
            CheckThrow = checkThrow;
            CheckAlloc = checkAlloc;
        }

        public string CallerName { get; }

        public IMethodSymbol Callee { get; }

        public Location Location { get; }

        public bool CheckThrow { get; }

        public bool CheckAlloc { get; }
    }
}
