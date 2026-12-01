using System.Collections.Immutable;
using Ferrous.Pedantic.Checkers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0418</c>) enforcing deep immutability on parameters,
/// fields, and properties annotated with <c>[Immutable]</c> (approximating Rust's <c>&amp;T</c>),
/// including local alias tracking, <c>ref</c>/<c>out</c>/<c>[BorrowMut]</c> passing, and
/// non-<c>readonly</c> struct method invocations.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ImmutabilityAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for mutating an <c>[Immutable]</c> parameter, field, or property.</summary>
    public const string ImmutableMutationDiagnosticId = FerrousDiagnostics.ImmutableMutation;

    private const string ImmutableAttributeName = "Ferrous.ImmutableAttribute";
    private const string BorrowMutAttributeName = "Ferrous.BorrowMutAttribute";
    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor ImmutableMutationRule = new(
        id: ImmutableMutationDiagnosticId,
        title: "Cannot mutate [Immutable] value",
        messageFormat: "cannot mutate [Immutable] '{0}' via '{1}'; help: remove the mutation, copy the data first, or remove [Immutable] if mutation is intended",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly HashSet<string> MutatingMethodNames =
    [
        "Add", "AddRange", "Remove", "RemoveAt", "RemoveAll", "Clear", "Insert", "InsertRange",
        "Sort", "Reverse", "Push", "Pop", "Enqueue", "Dequeue", "Append", "AppendLine", "Set",
        "TryAdd", "AddFirst", "AddLast", "RemoveFirst", "RemoveLast",
    ];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [ImmutableMutationRule];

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
            INamedTypeSymbol? immutableAttr = compilationContext.Compilation.GetTypeByMetadataName(ImmutableAttributeName);
            if (immutableAttr is null)
            {
                return;
            }

            INamedTypeSymbol? borrowMutAttr = compilationContext.Compilation.GetTypeByMetadataName(BorrowMutAttributeName);
            compilationContext.RegisterOperationBlockAction(
                blockContext => AnalyzeOperationBlock(blockContext, immutableAttr, borrowMutAttr));
        });
    }

    private static void AnalyzeOperationBlock(
        OperationBlockAnalysisContext context,
        INamedTypeSymbol immutableAttr,
        INamedTypeSymbol? borrowMutAttr)
    {
        bool isCtor = context.OwningSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor };
        var aliases = new Dictionary<ILocalSymbol, ISymbol>(SymbolEqualityComparer.Default);

        foreach (IOperation block in context.OperationBlocks)
        {
            CollectImmutableAliases(block, immutableAttr, aliases);
            foreach (IOperation op in block.DescendantsAndSelf())
            {
                InspectOperation(op, isCtor, immutableAttr, borrowMutAttr, aliases, context);
            }
        }
    }

    private static void CollectImmutableAliases(
        IOperation root,
        INamedTypeSymbol immutableAttr,
        Dictionary<ILocalSymbol, ISymbol> aliases)
    {
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (IOperation op in root.DescendantsAndSelf())
            {
                if (op is IVariableDeclaratorOperation { Initializer.Value: not null } decl
                    && !decl.Symbol.Type.IsValueType
                    && FindImmutableRoot(decl.Initializer.Value, immutableAttr, aliases, out _) is { } initRoot
                    && !aliases.ContainsKey(decl.Symbol))
                {
                    aliases[decl.Symbol] = initRoot;
                    changed = true;
                }
                else if (op is ISimpleAssignmentOperation { Target: ILocalReferenceOperation targetLocal } assign
                    && !targetLocal.Local.Type.IsValueType
                    && FindImmutableRoot(assign.Value, immutableAttr, aliases, out _) is { } assignedRoot
                    && !aliases.ContainsKey(targetLocal.Local))
                {
                    aliases[targetLocal.Local] = assignedRoot;
                    changed = true;
                }
            }
        }
    }

    private static void InspectOperation(
        IOperation op,
        bool isCtor,
        INamedTypeSymbol immutableAttr,
        INamedTypeSymbol? borrowMutAttr,
        Dictionary<ILocalSymbol, ISymbol> aliases,
        OperationBlockAnalysisContext context)
    {
        switch (op)
        {
            case IAssignmentOperation assign:
                ISymbol? assignRoot = FindImmutableRoot(assign.Target, immutableAttr, aliases, out bool isDirectRoot);
                if (assignRoot is not null && !(isDirectRoot && isCtor))
                {
                    // Allow rebinding a local alias variable itself; flag mutating members/elements of the aliased object.
                    if (assign.Target is ILocalReferenceOperation localTarget && aliases.ContainsKey(localTarget.Local))
                    {
                        return;
                    }

                    context.ReportDiagnostic(Diagnostic.Create(
                        ImmutableMutationRule,
                        assign.Syntax.GetLocation(),
                        assignRoot.Name,
                        assign.Target.Syntax.ToString()));
                }

                break;

            case IIncrementOrDecrementOperation incDec:
                if (FindImmutableRoot(incDec.Target, immutableAttr, aliases, out _) is { } incRoot)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        ImmutableMutationRule,
                        incDec.Syntax.GetLocation(),
                        incRoot.Name,
                        incDec.Syntax.ToString()));
                }

                break;

            case IInvocationOperation invocation:
                CheckInvocation(invocation, immutableAttr, borrowMutAttr, aliases, context);
                break;
        }
    }

    private static void CheckInvocation(
        IInvocationOperation invocation,
        INamedTypeSymbol immutableAttr,
        INamedTypeSymbol? borrowMutAttr,
        Dictionary<ILocalSymbol, ISymbol> aliases,
        OperationBlockAnalysisContext context)
    {
        if (invocation.Instance is not null
            && FindImmutableRoot(invocation.Instance, immutableAttr, aliases, out _) is { } receiverRoot)
        {
            bool isMutatingCollection = MutatingMethodNames.Contains(invocation.TargetMethod.Name);
            bool isNonReadOnlyStructMethod = invocation.Instance.Type is { IsValueType: true, SpecialType: SpecialType.None }
                && !invocation.TargetMethod.IsReadOnly
                && !invocation.TargetMethod.IsStatic
                && invocation.TargetMethod.Name is not ("GetType" or "ToString" or "GetHashCode" or "Equals");

            if (isMutatingCollection || isNonReadOnlyStructMethod)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ImmutableMutationRule,
                    invocation.Syntax.GetLocation(),
                    receiverRoot.Name,
                    $"{invocation.TargetMethod.Name}()"));
            }
        }

        foreach (IArgumentOperation arg in invocation.Arguments)
        {
            IParameterSymbol? param = arg.Parameter;
            if (param is null)
            {
                continue;
            }

            bool isMutableBorrow = param.RefKind is RefKind.Ref or RefKind.Out
                || (borrowMutAttr is not null && HasAttribute(param, borrowMutAttr));
            if (FindImmutableRoot(arg.Value, immutableAttr, aliases, out _) is { } argRoot)
            {
                if (isMutableBorrow)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        ImmutableMutationRule,
                        arg.Syntax.GetLocation(),
                        argRoot.Name,
                        $"passing by {(param.RefKind != RefKind.None ? param.RefKind.ToString().ToLowerInvariant() : "[BorrowMut]")} to '{invocation.TargetMethod.Name}()'"));
                }
                else if (InterproceduralHelper.CalleeMutatesParameter(
                    invocation.TargetMethod,
                    param.Ordinal,
                    MutatingMethodNames,
                    context.Compilation,
                    context.CancellationToken))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        ImmutableMutationRule,
                        arg.Syntax.GetLocation(),
                        argRoot.Name,
                        $"passing to mutating helper '{invocation.TargetMethod.Name}()'"));
                }
            }
        }
    }

    private static ISymbol? FindImmutableRoot(
        IOperation operation,
        INamedTypeSymbol immutableAttr,
        Dictionary<ILocalSymbol, ISymbol> aliases,
        out bool isDirectRoot)
    {
        isDirectRoot = true;
        IOperation? current = operation;
        while (current is not null)
        {
            switch (current)
            {
                case IConversionOperation conv:
                    current = conv.Operand;
                    continue;

                case IParameterReferenceOperation paramRef:
                    return HasAttribute(paramRef.Parameter, immutableAttr) ? paramRef.Parameter : null;

                case ILocalReferenceOperation localRef:
                    return aliases.TryGetValue(localRef.Local, out ISymbol? aliasedRoot) ? aliasedRoot : null;

                case IFieldReferenceOperation fieldRef:
                    if (HasAttribute(fieldRef.Field, immutableAttr))
                    {
                        return fieldRef.Field;
                    }

                    isDirectRoot = false;
                    current = fieldRef.Instance;
                    continue;

                case IPropertyReferenceOperation propRef:
                    if (HasAttribute(propRef.Property, immutableAttr))
                    {
                        return propRef.Property;
                    }

                    isDirectRoot = false;
                    current = propRef.Instance;
                    continue;

                case IArrayElementReferenceOperation arrRef:
                    isDirectRoot = false;
                    current = arrRef.ArrayReference;
                    continue;

                default:
                    return null;
            }
        }

        return null;
    }

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol attributeSymbol)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, attributeSymbol))
            {
                return true;
            }
        }

        return false;
    }
}
