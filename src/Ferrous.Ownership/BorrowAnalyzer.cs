using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Roslyn diagnostic analyzer enforcing Rust-inspired borrowing exclusivity (<c>FE0202</c>)
/// and lexical borrow escape prevention (<c>FE0203</c>) for <c>[Borrow]</c>, <c>[BorrowMut]</c>,
/// and <c>ref</c>/<c>in</c> parameters—including multi-statement <c>ref</c> local aliasing,
/// local-alias escape tracking, and collection-store escape detection.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class BorrowAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// Diagnostic ID reported when the same variable is simultaneously borrowed mutably and
    /// mutably/immutably in a single invocation or across live <c>ref</c> local statements.
    /// </summary>
    public const string ConflictingBorrowDiagnosticId = FerrousDiagnostics.ConflictingBorrow;

    /// <summary>
    /// Diagnostic ID reported when a <c>[Borrow]</c> or <c>[BorrowMut]</c> parameter (or its alias)
    /// escapes its lexical scope via return, field/property/collection store, or closure capture.
    /// </summary>
    public const string BorrowEscapeDiagnosticId = FerrousDiagnostics.BorrowEscape;

    private const string BorrowAttributeName = "Ferrous.BorrowAttribute";
    private const string BorrowMutAttributeName = "Ferrous.BorrowMutAttribute";
    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Ownership-Analyzer";

    private static readonly HashSet<string> CollectionStoreMethods =
    [
        "Add", "Insert", "Push", "Enqueue", "TryAdd", "AddFirst", "AddLast",
    ];

    private static readonly DiagnosticDescriptor ConflictingBorrowRule = new(
        id: ConflictingBorrowDiagnosticId,
        title: "Conflicting mutable borrow",
        messageFormat: "cannot borrow '{0}' as {1} because it is also borrowed as {2} in '{3}()'; help: pass distinct values or avoid aliasing a mutable borrow",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A value cannot be mutably borrowed while another mutable or shared borrow of the same value is active.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor BorrowEscapeRule = new(
        id: BorrowEscapeDiagnosticId,
        title: "Borrowed value escapes scope",
        messageFormat: "borrowed parameter '{0}' cannot escape '{1}()' via {2}; help: copy or clone the needed data instead of letting a borrowed reference outlive the call",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A [Borrow] or [BorrowMut] parameter must not be returned, stored in a field, property, or collection, or captured by a closure.",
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

            compilationContext.RegisterOperationBlockAction(
                blockContext => AnalyzeBlock(blockContext, borrowAttr, borrowMutAttr));
        });
    }

    private static void AnalyzeInvocation(
        OperationAnalysisContext context,
        INamedTypeSymbol? borrowAttr,
        INamedTypeSymbol? borrowMutAttr)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var borrows = new Dictionary<ISymbol, (bool IsMutable, bool IsReferenceReceiver, Location Location)>(SymbolEqualityComparer.Default);

        ISymbol? receiverSymbol = invocation.Instance is not null ? ExtractSymbol(invocation.Instance) : null;
        if (receiverSymbol is not null && invocation.Instance is not null)
        {
            bool isRefReceiver = invocation.Instance.Type?.IsReferenceType == true;
            borrows[receiverSymbol] = (false, isRefReceiver, invocation.Instance.Syntax.GetLocation());
        }

        foreach (IArgumentOperation arg in invocation.Arguments)
        {
            IParameterSymbol? param = arg.Parameter;
            if (param is null)
            {
                continue;
            }

            bool hasBorrowMutAttr = borrowMutAttr is not null && HasAttribute(param, borrowMutAttr);
            bool isMut = param.RefKind is RefKind.Ref or RefKind.Out || hasBorrowMutAttr;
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
            if (borrows.TryGetValue(target, out (bool IsMutable, bool IsReferenceReceiver, Location Location) existing))
            {
                // In C#, passing a reference-type variable both as receiver and as an `out` parameter
                // (e.g. `node.TryGetNext(key, out node)`) evaluates the receiver reference before writing
                // the `out` slot and does not alias mutable memory.
                if (param.RefKind == RefKind.Out && !hasBorrowMutAttr && existing.IsReferenceReceiver)
                {
                    continue;
                }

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
                borrows[target] = (isMut, false, argLocation);
            }
        }
    }

    private static void AnalyzeBlock(
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? borrowAttr,
        INamedTypeSymbol? borrowMutAttr)
    {
        if (context.OwningSymbol is not IMethodSymbol method)
        {
            return;
        }

        AnalyzeRefLocalAliases(context, method, borrowMutAttr);

        if (borrowAttr is null && borrowMutAttr is null)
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

        var aliases = new Dictionary<ILocalSymbol, IParameterSymbol>(SymbolEqualityComparer.Default);
        foreach (IOperation block in context.OperationBlocks)
        {
            CollectBorrowedAliases(block, borrowedParams, aliases);
            WalkForEscapes(block, method, borrowedParams, aliases, context);
        }
    }

    private static void AnalyzeRefLocalAliases(
        OperationBlockAnalysisContext context,
        IMethodSymbol method,
        INamedTypeSymbol? borrowMutAttr)
    {
        foreach (IOperation block in context.OperationBlocks)
        {
            // Collect ref / ref readonly locals bound to another local/parameter/field.
            var refBorrows = new Dictionary<ILocalSymbol, RefBorrowInfo>(SymbolEqualityComparer.Default);
            foreach (IOperation op in block.DescendantsAndSelf())
            {
                if (op is IVariableDeclaratorOperation { Symbol.RefKind: RefKind.Ref or RefKind.RefReadOnly, Initializer.Value: not null } decl
                    && ExtractSymbol(decl.Initializer.Value) is { } target)
                {
                    refBorrows[decl.Symbol] = new RefBorrowInfo(
                        target,
                        decl.Symbol.RefKind == RefKind.Ref,
                        decl.Syntax.GetLocation(),
                        decl.Syntax.SpanStart);
                }
            }

            if (refBorrows.Count == 0)
            {
                continue;
            }

            // Find the last source position where each ref local is referenced.
            var lastUsePos = new Dictionary<ILocalSymbol, int>(SymbolEqualityComparer.Default);
            foreach (IOperation op in block.DescendantsAndSelf())
            {
                if (op is ILocalReferenceOperation localRef && refBorrows.ContainsKey(localRef.Local))
                {
                    int pos = localRef.Syntax.SpanStart;
                    if (!lastUsePos.TryGetValue(localRef.Local, out int prev) || pos > prev)
                    {
                        lastUsePos[localRef.Local] = pos;
                    }
                }
            }

            // Flag any direct mutation or conflicting ref/out/[BorrowMut] on the borrowed target while the ref local is live.
            foreach (IOperation op in block.DescendantsAndSelf())
            {
                if (!TryGetDirectMutation(op, borrowMutAttr, out ISymbol? mutatedTarget))
                {
                    continue;
                }

                int mutPos = op.Syntax.SpanStart;
                foreach (KeyValuePair<ILocalSymbol, RefBorrowInfo> kv in refBorrows)
                {
                    RefBorrowInfo info = kv.Value;
                    if (SymbolEqualityComparer.Default.Equals(info.Target, mutatedTarget)
                        && mutPos > info.DeclPos
                        && lastUsePos.TryGetValue(kv.Key, out int lastPos)
                        && mutPos < lastPos)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            ConflictingBorrowRule,
                            op.Syntax.GetLocation(),
                            additionalLocations: [info.DeclLocation],
                            info.Target.Name,
                            "mutable",
                            info.IsMutable ? "mutable" : "immutable",
                            method.Name));
                    }
                }
            }
        }
    }

    private static bool TryGetDirectMutation(
        IOperation op,
        INamedTypeSymbol? borrowMutAttr,
        out ISymbol? target)
    {
        switch (op)
        {
            case ISimpleAssignmentOperation assign when !assign.IsRef:
                target = ExtractSymbol(assign.Target);
                return target is not null;
            case ICompoundAssignmentOperation comp:
                target = ExtractSymbol(comp.Target);
                return target is not null;
            case IIncrementOrDecrementOperation incDec:
                target = ExtractSymbol(incDec.Target);
                return target is not null;
            case IArgumentOperation { Parameter: not null } arg
                when arg.Parameter.RefKind is RefKind.Ref or RefKind.Out
                    || (borrowMutAttr is not null && HasAttribute(arg.Parameter, borrowMutAttr)):
                target = ExtractSymbol(arg.Value);
                return target is not null;
            default:
                target = null;
                return false;
        }
    }

    private static void CollectBorrowedAliases(
        IOperation root,
        HashSet<IParameterSymbol> borrowedParams,
        Dictionary<ILocalSymbol, IParameterSymbol> aliases)
    {
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (IOperation op in root.DescendantsAndSelf())
            {
                if (op is IVariableDeclaratorOperation { Initializer.Value: not null } decl
                    && ResolveBorrowedParameter(decl.Initializer.Value, borrowedParams, aliases) is { } initParam
                    && !aliases.ContainsKey(decl.Symbol))
                {
                    aliases[decl.Symbol] = initParam;
                    changed = true;
                }
                else if (op is ISimpleAssignmentOperation { Target: ILocalReferenceOperation targetLocal } assign
                    && ResolveBorrowedParameter(assign.Value, borrowedParams, aliases) is { } assignedParam
                    && !aliases.ContainsKey(targetLocal.Local))
                {
                    aliases[targetLocal.Local] = assignedParam;
                    changed = true;
                }
            }
        }
    }

    private static void WalkForEscapes(
        IOperation operation,
        IMethodSymbol owningMethod,
        HashSet<IParameterSymbol> borrowedParams,
        Dictionary<ILocalSymbol, IParameterSymbol> aliases,
        OperationBlockAnalysisContext context)
    {
        switch (operation)
        {
            case IReturnOperation { ReturnedValue: not null } ret:
                if (ResolveBorrowedParameter(ret.ReturnedValue, borrowedParams, aliases) is { } retParam)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        BorrowEscapeRule,
                        ret.ReturnedValue.Syntax.GetLocation(),
                        retParam.Name,
                        owningMethod.Name,
                        "returning it"));
                }

                break;

            case ISimpleAssignmentOperation assign
                when assign.Target is IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation:
                if (ResolveBorrowedParameter(assign.Value, borrowedParams, aliases) is { } storedParam)
                {
                    string reason = assign.Target is IArrayElementReferenceOperation or IPropertyReferenceOperation { Property.IsIndexer: true }
                        ? "storing it in a collection or array"
                        : "storing it in a field or property";
                    context.ReportDiagnostic(Diagnostic.Create(
                        BorrowEscapeRule,
                        assign.Value.Syntax.GetLocation(),
                        storedParam.Name,
                        owningMethod.Name,
                        reason));
                }

                break;

            case IInvocationOperation inv:
                bool isCollectionStore = inv.Instance is IFieldReferenceOperation or IPropertyReferenceOperation
                    && CollectionStoreMethods.Contains(inv.TargetMethod.Name);
                foreach (IArgumentOperation arg in inv.Arguments)
                {
                    if (ResolveBorrowedParameter(arg.Value, borrowedParams, aliases) is not { } passedParam)
                    {
                        continue;
                    }

                    if (isCollectionStore)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            BorrowEscapeRule,
                            arg.Value.Syntax.GetLocation(),
                            passedParam.Name,
                            owningMethod.Name,
                            "storing it in a collection"));
                    }
                    else if (arg.Parameter is not null
                        && BorrowInterproceduralHelper.CalleeEscapesParameter(
                            inv.TargetMethod,
                            arg.Parameter.Ordinal,
                            CollectionStoreMethods,
                            context.Compilation,
                            context.CancellationToken))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            BorrowEscapeRule,
                            arg.Value.Syntax.GetLocation(),
                            passedParam.Name,
                            owningMethod.Name,
                            $"passing it to '{inv.TargetMethod.Name}()', which stores or captures it"));
                    }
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
                            IParameterSymbol? escaped = captured switch
                            {
                                IParameterSymbol capParam when borrowedParams.Contains(capParam) => capParam,
                                ILocalSymbol capLocal when aliases.TryGetValue(capLocal, out IParameterSymbol? aliased) => aliased,
                                _ => null,
                            };
                            if (escaped is not null)
                            {
                                context.ReportDiagnostic(Diagnostic.Create(
                                    BorrowEscapeRule,
                                    lambda.Syntax.GetLocation(),
                                    escaped.Name,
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
            WalkForEscapes(child, owningMethod, borrowedParams, aliases, context);
        }
    }

    private static IParameterSymbol? ResolveBorrowedParameter(
        IOperation operation,
        HashSet<IParameterSymbol> borrowedParams,
        Dictionary<ILocalSymbol, IParameterSymbol> aliases)
    {
        return Unwrap(operation) switch
        {
            IParameterReferenceOperation paramRef when borrowedParams.Contains(paramRef.Parameter) => paramRef.Parameter,
            ILocalReferenceOperation localRef when aliases.TryGetValue(localRef.Local, out IParameterSymbol? aliased) => aliased,
            _ => null,
        };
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

    private readonly struct RefBorrowInfo(ISymbol target, bool isMutable, Location declLocation, int declPos)
    {
        public ISymbol Target { get; } = target;

        public bool IsMutable { get; } = isMutable;

        public Location DeclLocation { get; } = declLocation;

        public int DeclPos { get; } = declPos;
    }
}
