using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0418</c>) enforcing deep immutability on parameters,
/// fields, and properties annotated with <c>[Immutable]</c> (approximating Rust's <c>&amp;T</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ImmutabilityAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for mutating an <c>[Immutable]</c> parameter, field, or property.</summary>
    public const string ImmutableMutationDiagnosticId = "FE0418";

    private const string ImmutableAttributeName = "Ferrous.ImmutableAttribute";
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

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeAssignment(opContext, immutableAttr),
                OperationKind.SimpleAssignment,
                OperationKind.CompoundAssignment);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeIncrementOrDecrement(opContext, immutableAttr),
                OperationKind.Increment,
                OperationKind.Decrement);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeInvocation(opContext, immutableAttr),
                OperationKind.Invocation);
        });
    }

    private static void AnalyzeAssignment(OperationAnalysisContext context, INamedTypeSymbol immutableAttr)
    {
        var assign = (IAssignmentOperation)context.Operation;
        ISymbol? root = FindImmutableRoot(assign.Target, immutableAttr, out bool isDirectRoot);
        if (root is null)
        {
            return;
        }

        // Allow initializing an [Immutable] field/property inside a constructor
        if (isDirectRoot && context.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor })
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ImmutableMutationRule,
            assign.Syntax.GetLocation(),
            root.Name,
            assign.Target.Syntax.ToString()));
    }

    private static void AnalyzeIncrementOrDecrement(OperationAnalysisContext context, INamedTypeSymbol immutableAttr)
    {
        var incDec = (IIncrementOrDecrementOperation)context.Operation;
        ISymbol? root = FindImmutableRoot(incDec.Target, immutableAttr, out _);
        if (root is null)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ImmutableMutationRule,
            incDec.Syntax.GetLocation(),
            root.Name,
            incDec.Syntax.ToString()));
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, INamedTypeSymbol immutableAttr)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (invocation.Instance is null || !MutatingMethodNames.Contains(invocation.TargetMethod.Name))
        {
            return;
        }

        ISymbol? root = FindImmutableRoot(invocation.Instance, immutableAttr, out _);
        if (root is null)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ImmutableMutationRule,
            invocation.Syntax.GetLocation(),
            root.Name,
            $"{invocation.TargetMethod.Name}()"));
    }

    private static ISymbol? FindImmutableRoot(IOperation operation, INamedTypeSymbol immutableAttr, out bool isDirectRoot)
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
