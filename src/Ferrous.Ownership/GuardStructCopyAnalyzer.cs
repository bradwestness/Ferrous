using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Ownership;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0205</c>) that flags copying a <c>[MustUse]</c> disposable
/// guard struct (such as <c>AsyncMutexGuard&lt;T&gt;</c>, <c>AsyncReadGuard&lt;T&gt;</c>,
/// <c>AsyncWriteGuard&lt;T&gt;</c>, <c>MutexGuard&lt;T&gt;</c>, <c>ReadGuard&lt;T&gt;</c>,
/// <c>WriteGuard&lt;T&gt;</c>, <c>ScopeGuard</c>, or <c>RentedBuffer&lt;T&gt;</c>) or known
/// mutable BCL guard structs (<c>System.Buffers.MemoryHandle</c>, <c>System.Threading.Lock.Scope</c>,
/// <c>System.Threading.AsyncFlowControl</c>) by value.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class GuardStructCopyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// Diagnostic ID reported when a disposable guard struct is copied by value.
    /// </summary>
    public const string DiagnosticId = FerrousDiagnostics.GuardStructCopied;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Ownership-Analyzer";

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Do not copy disposable guard structs",
        messageFormat: "copying disposable guard struct '{0}' creates an independent copy that can double-dispose or release the resource prematurely; help: keep the guard in a single 'using' variable, pass its inner value, or pass it by 'in'/'ref' instead of by value",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Value-type RAII guards marked [MustUse] and mutable BCL guard structs (such as MemoryHandle, Lock.Scope, and AsyncFlowControl) own a unique lock, pin, or resource lease. Copying them via assignment, by-value argument passing, 'with' expressions, or boxing creates independent copies that can double-dispose or invalidate the lease.",
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterOperationAction(
            AnalyzeVariableInitializer,
            OperationKind.VariableInitializer);
        context.RegisterOperationAction(
            AnalyzeSimpleAssignment,
            OperationKind.SimpleAssignment);
        context.RegisterOperationAction(
            AnalyzeDeconstructionAssignment,
            OperationKind.DeconstructionAssignment);
        context.RegisterOperationAction(
            AnalyzeCoalesceAssignment,
            OperationKind.CoalesceAssignment);
        context.RegisterOperationAction(
            AnalyzeArgument,
            OperationKind.Argument);
        context.RegisterOperationAction(
            AnalyzeWithExpression,
            OperationKind.With);
        context.RegisterOperationAction(
            AnalyzeBoxingConversion,
            OperationKind.Conversion);
        context.RegisterOperationAction(
            AnalyzeTuple,
            OperationKind.Tuple);
        context.RegisterOperationAction(
            AnalyzeReturn,
            OperationKind.Return);
        context.RegisterOperationAction(
            AnalyzeYieldReturn,
            OperationKind.YieldReturn);
        context.RegisterOperationAction(
            AnalyzeUsing,
            OperationKind.Using);
        context.RegisterOperationAction(
            AnalyzeCollectionExpression,
            OperationKind.CollectionExpression);
        context.RegisterOperationAction(
            AnalyzeArrayInitializer,
            OperationKind.ArrayInitializer);
        context.RegisterOperationAction(
            AnalyzeFieldInitializer,
            OperationKind.FieldInitializer);
        context.RegisterOperationAction(
            AnalyzePropertyInitializer,
            OperationKind.PropertyInitializer);
        context.RegisterOperationAction(
            AnalyzeDelegateCreation,
            OperationKind.DelegateCreation);
        context.RegisterOperationAction(
            AnalyzePattern,
            OperationKind.DeclarationPattern,
            OperationKind.RecursivePattern);
    }

    private static void AnalyzeVariableInitializer(OperationAnalysisContext context)
    {
        var init = (IVariableInitializerOperation)context.Operation;
        if (init.Parent is IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None })
        {
            return;
        }

        ReportIfExistingGuardCopied(context, init.Value);
    }

    private static void AnalyzeSimpleAssignment(OperationAnalysisContext context)
    {
        var assignment = (ISimpleAssignmentOperation)context.Operation;

        // Ref reassignments (`alias = ref other;`) and discards (`_ = guard;`) do not create a value copy.
        if (assignment.IsRef || assignment.Target is IDiscardOperation)
        {
            return;
        }

        // Assigning an owned, non-using, non-ref local guard to an `out` parameter transfers ownership out (like `return guard;`).
        if (assignment.Target is IParameterReferenceOperation { Parameter.RefKind: RefKind.Out }
            && GuardStructClassifier.IsOwnedMovableLocal(
                context,
                assignment,
                GuardOperationInspector.UnwrapGuardValueConversionsAndParentheses(assignment.Value)))
        {
            return;
        }

        ReportIfExistingGuardCopied(context, assignment.Value);
    }

    private static void AnalyzeDeconstructionAssignment(OperationAnalysisContext context)
    {
        var deconstruct = (IDeconstructionAssignmentOperation)context.Operation;
        AnalyzeDeconstructionPair(context, deconstruct.Target, deconstruct.Value);
    }

    private static void AnalyzeDeconstructionPair(
        OperationAnalysisContext context,
        IOperation target,
        IOperation value)
    {
        IOperation unwrappedTarget = target is IDeclarationExpressionOperation declTarget
            ? declTarget.Expression
            : target;
        if (unwrappedTarget is not ITupleOperation targetTuple)
        {
            return;
        }

        IOperation unwrappedValue = GuardOperationInspector.UnwrapConversionAndParentheses(value);
        if (unwrappedValue is ITupleOperation valueTuple)
        {
            int count = Math.Min(targetTuple.Elements.Length, valueTuple.Elements.Length);
            for (int i = 0; i < count; i++)
            {
                IOperation elemTarget = targetTuple.Elements[i];
                if (elemTarget is IDeclarationExpressionOperation declElem)
                {
                    elemTarget = declElem.Expression;
                }

                if (elemTarget is ITupleOperation)
                {
                    AnalyzeDeconstructionPair(context, elemTarget, valueTuple.Elements[i]);
                }
            }

            return;
        }

        if (unwrappedValue.Type is not { IsValueType: false }
            && !GuardOperationInspector.IsExistingStorageReference(unwrappedValue))
        {
            return;
        }

        ReportDeconstructedGuardTargets(context, targetTuple, unwrappedValue.Type);
    }

    private static void ReportDeconstructedGuardTargets(
        OperationAnalysisContext context,
        ITupleOperation targetTuple,
        ITypeSymbol? sourceType)
    {
        ITypeSymbol?[]? rhsElementTypes = GuardPatternInspector.TryGetDeconstructElementTypes(
            sourceType,
            targetTuple.Elements.Length);

        for (int i = 0; i < targetTuple.Elements.Length; i++)
        {
            IOperation elemTarget = targetTuple.Elements[i];
            if (elemTarget is IDeclarationExpressionOperation declElem)
            {
                elemTarget = declElem.Expression;
            }

            if (elemTarget is IDiscardOperation)
            {
                continue;
            }

            ITypeSymbol? rhsElemType = rhsElementTypes is not null && i < rhsElementTypes.Length
                ? rhsElementTypes[i]
                : null;

            if (elemTarget is ITupleOperation nestedTarget)
            {
                ReportDeconstructedGuardTargets(context, nestedTarget, rhsElemType);
                continue;
            }

            if (GuardStructClassifier.TryGetGuardStructType(elemTarget.Type, out INamedTypeSymbol? guardType)
                || GuardStructClassifier.TryGetGuardStructType(rhsElemType, out guardType))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    Rule,
                    elemTarget.Syntax.GetLocation(),
                    guardType!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
            }
        }
    }

    private static void AnalyzeCoalesceAssignment(OperationAnalysisContext context)
    {
        var coalesceAssign = (ICoalesceAssignmentOperation)context.Operation;
        ReportIfExistingGuardCopied(context, coalesceAssign.Value);
    }

    private static void AnalyzeArgument(OperationAnalysisContext context)
    {
        var argument = (IArgumentOperation)context.Operation;
        if (argument.Parameter is null)
        {
            return;
        }

        // Direct `in`/`ref`/`ref readonly`/`out` borrows do not copy, UNLESS a conversion
        // (such as boxing to `in IDisposable`/`in object`, lifting to `in Guard?`, or an explicit cast)
        // or a non-ref value-producing expression (`?:`, `??`, `switch`, `?.`) materializes a copied temporary.
        if (argument.Parameter.RefKind != RefKind.None
            && !GuardOperationInspector.CreatesTemporaryCopyForRefArgument(argument.Value))
        {
            return;
        }

        IOperation value = GuardOperationInspector.UnwrapConversionAndParentheses(argument.Value);
        ReportIfExistingGuardCopied(context, value, argument.Value.Syntax.GetLocation());
    }

    private static void AnalyzeWithExpression(OperationAnalysisContext context)
    {
        var withOp = (IWithOperation)context.Operation;
        if (GuardStructClassifier.TryGetGuardStructType(withOp.Type, out INamedTypeSymbol? guardType))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                withOp.Syntax.GetLocation(),
                guardType!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        }
    }

    private static void AnalyzeBoxingConversion(OperationAnalysisContext context)
    {
        var conversion = (IConversionOperation)context.Operation;
        if (GuardOperationInspector.IsInsideArgumentConversionChain(conversion)
            || conversion.Type is not { IsReferenceType: true })
        {
            return;
        }

        ReportIfExistingGuardCopied(context, conversion.Operand, conversion.Syntax.GetLocation());
    }

    private static void AnalyzeTuple(OperationAnalysisContext context)
    {
        var tuple = (ITupleOperation)context.Operation;
        if (GuardOperationInspector.IsDeconstructionTarget(tuple))
        {
            return;
        }

        foreach (IOperation element in tuple.Elements)
        {
            ReportIfExistingGuardCopied(context, element);
        }
    }

    private static void AnalyzeReturn(OperationAnalysisContext context)
    {
        var returnOp = (IReturnOperation)context.Operation;
        if (returnOp.ReturnedValue is null || GuardStructClassifier.IsRefReturn(context, returnOp))
        {
            return;
        }

        ReportIfExistingGuardCopied(
            context,
            returnOp.ReturnedValue,
            locationOverride: null,
            allowOwnedMoveFrom: returnOp);
    }

    private static void AnalyzeYieldReturn(OperationAnalysisContext context)
    {
        var returnOp = (IReturnOperation)context.Operation;
        if (returnOp.ReturnedValue is not null)
        {
            ReportIfExistingGuardCopied(context, returnOp.ReturnedValue);
        }
    }

    private static void AnalyzeUsing(OperationAnalysisContext context)
    {
        var usingOp = (IUsingOperation)context.Operation;
        if (usingOp.Resources is IVariableDeclarationGroupOperation)
        {
            return;
        }

        ReportIfExistingGuardCopied(
            context,
            usingOp.Resources,
            locationOverride: null,
            allowOwnedMoveFrom: usingOp);
    }

    private static void AnalyzeCollectionExpression(OperationAnalysisContext context)
    {
        var collection = (ICollectionExpressionOperation)context.Operation;
        foreach (IOperation element in collection.Elements)
        {
            ReportIfExistingGuardCopied(context, element);
        }
    }

    private static void AnalyzeArrayInitializer(OperationAnalysisContext context)
    {
        var arrayInit = (IArrayInitializerOperation)context.Operation;
        foreach (IOperation element in arrayInit.ElementValues)
        {
            ReportIfExistingGuardCopied(context, element);
        }
    }

    private static void AnalyzeFieldInitializer(OperationAnalysisContext context)
    {
        var fieldInit = (IFieldInitializerOperation)context.Operation;
        foreach (IFieldSymbol field in fieldInit.InitializedFields)
        {
            if (field.RefKind != RefKind.None)
            {
                return;
            }
        }

        ReportIfExistingGuardCopied(context, fieldInit.Value);
    }

    private static void AnalyzePropertyInitializer(OperationAnalysisContext context)
    {
        var propInit = (IPropertyInitializerOperation)context.Operation;
        foreach (IPropertySymbol property in propInit.InitializedProperties)
        {
            if (property.RefKind != RefKind.None)
            {
                return;
            }
        }

        ReportIfExistingGuardCopied(context, propInit.Value);
    }

    private static void AnalyzeDelegateCreation(OperationAnalysisContext context)
    {
        var delegateOp = (IDelegateCreationOperation)context.Operation;
        if (delegateOp.Target is IMethodReferenceOperation { Instance: { } instance })
        {
            ReportIfExistingGuardCopied(context, instance, delegateOp.Syntax.GetLocation());
        }
    }

    private static void AnalyzePattern(OperationAnalysisContext context)
    {
        var pattern = (IPatternOperation)context.Operation;
        ISymbol? declaredSymbol = pattern switch
        {
            IDeclarationPatternOperation decl => decl.DeclaredSymbol,
            IRecursivePatternOperation rec => rec.DeclaredSymbol,
            _ => null,
        };

        if (declaredSymbol is not ILocalSymbol)
        {
            return;
        }

        if (!GuardPatternInspector.TryFindExistingPatternGuard(pattern, out INamedTypeSymbol? guardType))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            Rule,
            pattern.Syntax.GetLocation(),
            guardType!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static void ReportIfExistingGuardCopied(
        OperationAnalysisContext context,
        IOperation value,
        Location? locationOverride = null,
        IOperation? allowOwnedMoveFrom = null)
    {
        IOperation unwrapped = GuardOperationInspector.UnwrapGuardValueConversionsAndParentheses(value);
        switch (unwrapped)
        {
            case IConditionalOperation conditional:
                ReportIfExistingGuardCopied(context, conditional.WhenTrue, locationOverride: null, allowOwnedMoveFrom);
                if (conditional.WhenFalse is not null)
                {
                    ReportIfExistingGuardCopied(context, conditional.WhenFalse, locationOverride: null, allowOwnedMoveFrom);
                }

                return;

            case ICoalesceOperation coalesce:
                ReportIfExistingGuardCopied(context, coalesce.Value, locationOverride: null, allowOwnedMoveFrom);
                ReportIfExistingGuardCopied(context, coalesce.WhenNull, locationOverride: null, allowOwnedMoveFrom);
                return;

            case ISwitchExpressionOperation switchExpr:
                foreach (ISwitchExpressionArmOperation arm in switchExpr.Arms)
                {
                    ReportIfExistingGuardCopied(context, arm.Value, locationOverride: null, allowOwnedMoveFrom);
                }

                return;

            case IConditionalAccessOperation condAccess:
                ReportIfExistingGuardCopied(context, condAccess.WhenNotNull, locationOverride: null, allowOwnedMoveFrom);
                return;
        }

        if (allowOwnedMoveFrom is not null
            && (GuardStructClassifier.IsOwnedMovableLocal(context, allowOwnedMoveFrom, unwrapped)
                || GuardStructClassifier.IsOwnedMovableParameter(context, allowOwnedMoveFrom, unwrapped)))
        {
            return;
        }

        if (!GuardOperationInspector.IsExistingStorageReference(unwrapped)
            || !GuardStructClassifier.TryGetGuardStructType(unwrapped.Type, out INamedTypeSymbol? guardType))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            Rule,
            locationOverride ?? unwrapped.Syntax.GetLocation(),
            guardType!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }
}
