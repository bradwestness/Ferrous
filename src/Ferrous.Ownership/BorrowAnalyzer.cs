using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Roslyn diagnostic analyzer enforcing Rust-inspired borrowing exclusivity (<c>FE0202</c>)
/// and lexical borrow escape prevention (<c>FE0203</c>) for <c>[Borrow]</c>, <c>[BorrowMut]</c>,
/// and <c>ref</c>/<c>in</c> parameters.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class BorrowAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// Diagnostic ID reported when the same variable is simultaneously borrowed mutably and
    /// mutably/immutably in a single invocation (aliasing-XOR-mutability violation).
    /// </summary>
    public const string ConflictingBorrowDiagnosticId = "FE0202";

    /// <summary>
    /// Diagnostic ID reported when a <c>[Borrow]</c> or <c>[BorrowMut]</c> parameter escapes
    /// its lexical scope (returned, stored in a field/property, or captured by a closure).
    /// </summary>
    public const string BorrowEscapeDiagnosticId = "FE0203";

    private const string BorrowAttributeName = "Ferrous.BorrowAttribute";
    private const string BorrowMutAttributeName = "Ferrous.BorrowMutAttribute";
    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Ownership-Analyzer";

    private static readonly DiagnosticDescriptor ConflictingBorrowRule = new(
        id: ConflictingBorrowDiagnosticId,
        title: "Conflicting mutable borrow",
        messageFormat: "cannot borrow '{0}' as {1} because it is also borrowed as {2} in '{3}()'; help: pass distinct values or avoid aliasing a mutable borrow",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A value cannot be mutably borrowed while another mutable or shared borrow of the same value is active in the same call.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor BorrowEscapeRule = new(
        id: BorrowEscapeDiagnosticId,
        title: "Borrowed value escapes scope",
        messageFormat: "borrowed parameter '{0}' cannot escape '{1}()' via {2}; help: copy or clone the needed data instead of letting a borrowed reference outlive the call",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A [Borrow] or [BorrowMut] parameter must not be returned, stored in a field or property, or captured by a closure.",
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [ConflictingBorrowRule, BorrowEscapeRule];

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
            INamedTypeSymbol? borrowAttr = compilationContext.Compilation.GetTypeByMetadataName(BorrowAttributeName);
            INamedTypeSymbol? borrowMutAttr = compilationContext.Compilation.GetTypeByMetadataName(BorrowMutAttributeName);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeInvocation(opContext, borrowAttr, borrowMutAttr),
                OperationKind.Invocation);

            if (borrowAttr is not null || borrowMutAttr is not null)
            {
                compilationContext.RegisterOperationBlockAction(
                    blockContext => AnalyzeBorrowEscapes(blockContext, borrowAttr, borrowMutAttr));
            }
        });
    }

    private static void AnalyzeInvocation(
        OperationAnalysisContext context,
        INamedTypeSymbol? borrowAttr,
        INamedTypeSymbol? borrowMutAttr)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var borrows = new Dictionary<ISymbol, (bool IsMutable, Location Location)>(SymbolEqualityComparer.Default);

        // If instance method, treat the receiver as a shared borrow if any argument mutably borrows the same symbol.
        ISymbol? receiverSymbol = invocation.Instance is not null ? ExtractSymbol(invocation.Instance) : null;
        if (receiverSymbol is not null && invocation.Instance is not null)
        {
            borrows[receiverSymbol] = (false, invocation.Instance.Syntax.GetLocation());
        }

        foreach (IArgumentOperation arg in invocation.Arguments)
        {
            IParameterSymbol? param = arg.Parameter;
            if (param is null)
            {
                continue;
            }

            bool isMut = param.RefKind is RefKind.Ref or RefKind.Out
                || (borrowMutAttr is not null && HasAttribute(param, borrowMutAttr));
            bool isShared = !isMut && (param.RefKind is RefKind.In or RefKind.RefReadOnlyParameter
                || (borrowAttr is not null && HasAttribute(param, borrowAttr)));

            if (!isMut && !isShared)
            {
                continue;
            }

            ISymbol? target = ExtractSymbol(arg.Value);
            if (target is null)
            {
                continue;
            }

            Location argLocation = arg.Syntax.GetLocation();
            if (borrows.TryGetValue(target, out (bool IsMutable, Location Location) existing))
            {
                if (isMut || existing.IsMutable)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        ConflictingBorrowRule,
                        argLocation,
                        additionalLocations: [existing.Location],
                        target.Name,
                        isMut ? "mutable" : "immutable",
                        existing.IsMutable ? "mutable" : "immutable",
                        invocation.TargetMethod.Name));
                }
            }
            else
            {
                borrows[target] = (isMut, argLocation);
            }
        }
    }

    private static void AnalyzeBorrowEscapes(
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? borrowAttr,
        INamedTypeSymbol? borrowMutAttr)
    {
        if (context.OwningSymbol is not IMethodSymbol method)
        {
            return;
        }

        HashSet<IParameterSymbol>? borrowedParams = null;
        foreach (IParameterSymbol param in method.Parameters)
        {
            if ((borrowAttr is not null && HasAttribute(param, borrowAttr))
                || (borrowMutAttr is not null && HasAttribute(param, borrowMutAttr)))
            {
                borrowedParams ??= new HashSet<IParameterSymbol>(SymbolEqualityComparer.Default);
                borrowedParams.Add(param);
            }
        }

        if (borrowedParams is null)
        {
            return;
        }

        foreach (IOperation block in context.OperationBlocks)
        {
            WalkForEscapes(block, method, borrowedParams, context);
        }
    }

    private static void WalkForEscapes(
        IOperation operation,
        IMethodSymbol owningMethod,
        HashSet<IParameterSymbol> borrowedParams,
        OperationBlockAnalysisContext context)
    {
        switch (operation)
        {
            case IReturnOperation ret when ret.ReturnedValue is not null:
                if (ExtractParameter(ret.ReturnedValue) is { } retParam && borrowedParams.Contains(retParam))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        BorrowEscapeRule,
                        ret.ReturnedValue.Syntax.GetLocation(),
                        retParam.Name,
                        owningMethod.Name,
                        "returning it"));
                }

                break;

            case ISimpleAssignmentOperation assign when assign.Target is IFieldReferenceOperation or IPropertyReferenceOperation:
                if (ExtractParameter(assign.Value) is { } storedParam && borrowedParams.Contains(storedParam))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        BorrowEscapeRule,
                        assign.Value.Syntax.GetLocation(),
                        storedParam.Name,
                        owningMethod.Name,
                        "storing it in a field or property"));
                }

                break;

            case IAnonymousFunctionOperation lambda:
                SemanticModel? semanticModel = lambda.SemanticModel;
                if (semanticModel is not null)
                {
                    DataFlowAnalysis? flow = semanticModel.AnalyzeDataFlow(lambda.Syntax);
                    if (flow is not null && flow.Succeeded)
                    {
                        foreach (ISymbol captured in flow.CapturedInside)
                        {
                            if (captured is IParameterSymbol capParam && borrowedParams.Contains(capParam))
                            {
                                context.ReportDiagnostic(Diagnostic.Create(
                                    BorrowEscapeRule,
                                    lambda.Syntax.GetLocation(),
                                    capParam.Name,
                                    owningMethod.Name,
                                    "capturing it in a closure"));
                            }
                        }
                    }
                }

                return;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            WalkForEscapes(child, owningMethod, borrowedParams, context);
        }
    }

    private static ISymbol? ExtractSymbol(IOperation operation)
    {
        IOperation current = Unwrap(operation);
        return current switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation param => param.Parameter,
            IFieldReferenceOperation field when field.Instance is null or IInstanceReferenceOperation => field.Field,
            _ => null,
        };
    }

    private static IParameterSymbol? ExtractParameter(IOperation operation)
    {
        return Unwrap(operation) is IParameterReferenceOperation paramRef ? paramRef.Parameter : null;
    }

    private static IOperation Unwrap(IOperation operation)
    {
        IOperation current = operation;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current;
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
