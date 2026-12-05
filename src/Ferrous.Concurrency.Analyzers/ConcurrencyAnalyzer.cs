using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// Roslyn analyzer enforcing Rust-inspired concurrency safety:
/// <list type="bullet">
///   <item><description><c>FE0500</c>: Thread-confined (<c>!Send</c>) value or unsynchronized mutable local captured across a thread boundary.</description></item>
///   <item><description><c>FE0501</c>: Unsynchronized mutable static field or property (<c>static mut</c>).</description></item>
/// </list>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ConcurrencyAnalyzer : DiagnosticAnalyzer
{
    private const string HelpUri = "https://github.com/bradwestness/Ferrous/wiki/Concurrency-Analyzers";

    /// <summary>FE0500: Thread-confined value or unsynchronized mutable local captured across a thread boundary.</summary>
    public static readonly DiagnosticDescriptor ThreadConfinedCaptureRule = new(
        id: FerrousDiagnostics.ThreadConfinedCapture,
        title: "Thread-confined or unsynchronized mutable value captured across thread boundary",
        messageFormat: "cannot send thread-confined value '{0}' of type '{1}' across thread boundary '{2}'; help: wrap it in 'Mutex<T>' / 'AsyncMutex<T>', use a thread-safe collection or 'Interlocked', or copy immutable data before dispatching",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri);

    /// <summary>FE0501: Unsynchronized mutable static field or property.</summary>
    public static readonly DiagnosticDescriptor MutableStaticFieldRule = new(
        id: FerrousDiagnostics.MutableStaticState,
        title: "Mutable static field or property is not thread-safe",
        messageFormat: "mutable static field '{0}' of type '{1}' is not thread-safe; help: make it 'readonly' with an immutable type ('FrozenDictionary'/'FrozenSet'/'ImmutableArray'), wrap it in 'Mutex<T>' / 'Concurrent*', use 'Interlocked', or mark it '[ThreadStatic]'",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri,
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(ThreadConfinedCaptureRule, MutableStaticFieldRule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            var cache = new ConcurrentDictionary<ITypeSymbol, bool>(SymbolEqualityComparer.Default);
            var staticFieldTracker = new StaticFieldUsageTracker();

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeInvocation(opContext, cache),
                OperationKind.Invocation);
            compilationContext.RegisterOperationAction(
                opContext => AnalyzeObjectCreation(opContext, cache),
                OperationKind.ObjectCreation);
            compilationContext.RegisterOperationAction(
                opContext => staticFieldTracker.RecordReference((IFieldReferenceOperation)opContext.Operation),
                OperationKind.FieldReference);
            compilationContext.RegisterSymbolAction(
                symContext => AnalyzeField(symContext, staticFieldTracker),
                SymbolKind.Field);
            compilationContext.RegisterSymbolAction(AnalyzeProperty, SymbolKind.Property);
            compilationContext.RegisterCompilationEndAction(
                endContext => staticFieldTracker.ReportDiagnostics(field => ReportMutableStaticField(endContext, field)));
        });
    }

    private static void AnalyzeInvocation(
        OperationAnalysisContext context,
        ConcurrentDictionary<ITypeSymbol, bool> cache)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        var boundaryName = GetThreadBoundaryName(method);
        if (boundaryName is null)
        {
            return;
        }

        bool checkStateArg = IsQueueUserWorkItem(method);
        bool checkChannelItemArg = IsChannelWrite(method);
        foreach (var arg in invocation.Arguments)
        {
            var value = UnwrapConversions(arg.Value);
            if (value is IAnonymousFunctionOperation lambda)
            {
                CheckLambdaCaptures(context, lambda, boundaryName, cache);
            }
            else if (value is IArrayCreationOperation { Initializer: not null } arrayCreation)
            {
                foreach (var element in arrayCreation.Initializer.ElementValues)
                {
                    if (UnwrapConversions(element) is IAnonymousFunctionOperation elementLambda)
                    {
                        CheckLambdaCaptures(context, elementLambda, boundaryName, cache);
                    }
                }
            }
            else if (checkStateArg && arg.Parameter?.Name == "state")
            {
                CheckStateArgument(context, value, boundaryName, cache);
            }
            else if (checkChannelItemArg && arg.Parameter?.Name == "item")
            {
                CheckStateArgument(context, value, boundaryName, cache);
            }
        }
    }

    private static void AnalyzeObjectCreation(
        OperationAnalysisContext context,
        ConcurrentDictionary<ITypeSymbol, bool> cache)
    {
        var creation = (IObjectCreationOperation)context.Operation;
        if (creation.Type?.ToDisplayString() != "System.Threading.Thread")
        {
            return;
        }

        foreach (var arg in creation.Arguments)
        {
            var value = UnwrapConversions(arg.Value);
            if (value is IAnonymousFunctionOperation lambda)
            {
                CheckLambdaCaptures(context, lambda, "new Thread(...)", cache);
            }
        }
    }

    private static void AnalyzeField(SymbolAnalysisContext context, StaticFieldUsageTracker tracker)
    {
        var field = (IFieldSymbol)context.Symbol;
        if (!field.IsStatic || field.IsConst || field.IsImplicitlyDeclared)
        {
            return;
        }

        if (ConcurrencyTypeInspector.HasAttribute(field, "System.ThreadStaticAttribute"))
        {
            return;
        }

        bool isUnsafe = !field.IsReadOnly || ConcurrencyTypeInspector.IsMutableCollectionOrArray(field.Type);
        if (!isUnsafe)
        {
            return;
        }

        if (StaticFieldUsageTracker.IsNonPublicField(field))
        {
            tracker.RegisterCandidate(field);
            return;
        }

        var location = field.Locations.Length > 0 ? field.Locations[0] : Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            MutableStaticFieldRule,
            location,
            field.Name,
            field.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static void ReportMutableStaticField(CompilationAnalysisContext context, IFieldSymbol field)
    {
        var location = field.Locations.Length > 0 ? field.Locations[0] : Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            MutableStaticFieldRule,
            location,
            field.Name,
            field.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static void AnalyzeProperty(SymbolAnalysisContext context)
    {
        var prop = (IPropertySymbol)context.Symbol;
        if (!prop.IsStatic || prop.IsImplicitlyDeclared)
        {
            return;
        }

        if (ConcurrencyTypeInspector.HasAttribute(prop, "System.ThreadStaticAttribute"))
        {
            return;
        }

        bool isUnsafe = prop.SetMethod is not null
            || ConcurrencyTypeInspector.IsMutableCollectionOrArray(prop.Type);
        if (!isUnsafe)
        {
            return;
        }

        var location = prop.Locations.Length > 0 ? prop.Locations[0] : Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            MutableStaticFieldRule,
            location,
            prop.Name,
            prop.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static void CheckLambdaCaptures(
        OperationAnalysisContext context,
        IAnonymousFunctionOperation lambda,
        string boundaryName,
        ConcurrentDictionary<ITypeSymbol, bool> cache)
    {
        var semanticModel = lambda.SemanticModel;
        if (semanticModel is null)
        {
            return;
        }

        var dataFlow = semanticModel.AnalyzeDataFlow(lambda.Syntax);
        if (dataFlow is null || !dataFlow.Succeeded)
        {
            return;
        }

        var writtenInside = new HashSet<ISymbol>(dataFlow.WrittenInside, SymbolEqualityComparer.Default);
        var reported = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var captured in dataFlow.CapturedInside)
        {
            if (!reported.Add(captured))
            {
                continue;
            }

            var capturedType = GetSymbolType(captured);
            if (capturedType is null)
            {
                continue;
            }

            bool isThisCapture = captured is IParameterSymbol { IsThis: true };
            bool isConfined;
            if (isThisCapture)
            {
                isConfined = ConcurrencyTypeInspector.IsExplicitlyThreadConfined(capturedType);
            }
            else if (ConcurrencyTypeInspector.IsKnownThreadUnsafeCollection(capturedType)
                && !ConcurrencyTypeInspector.IsExplicitlyThreadConfined(capturedType))
            {
                isConfined = writtenInside.Contains(captured)
                    || StaticFieldUsageTracker.IsCollectionMutatedOrEscapedInLambda(lambda.Body, captured)
                    || StaticFieldUsageTracker.IsCollectionMutatedAfterBoundary(context.Operation, captured);
            }
            else
            {
                isConfined = ConcurrencyTypeInspector.IsThreadConfined(capturedType, cache);
            }

            bool isUnsynchronizedMutation = !isConfined
                && writtenInside.Contains(captured)
                && HasUnsynchronizedWrite(lambda.Body, captured);

            if (isConfined || isUnsynchronizedMutation)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ThreadConfinedCaptureRule,
                    lambda.Syntax.GetLocation(),
                    captured.Name,
                    capturedType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    boundaryName));
            }
        }
    }

    private static bool HasUnsynchronizedWrite(IOperation body, ISymbol targetSymbol)
    {
        foreach (IOperation op in body.DescendantsAndSelf())
        {
            switch (op)
            {
                case IAssignmentOperation assign when ReferencesSymbol(assign.Target, targetSymbol):
                    return true;
                case IIncrementOrDecrementOperation incDec when ReferencesSymbol(incDec.Target, targetSymbol):
                    return true;
                case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } arg
                    when ReferencesSymbol(arg.Value, targetSymbol) && !IsInterlockedCall(arg.Parent):
                    return true;
            }
        }

        return false;
    }

    private static bool IsInterlockedCall(IOperation? parent)
    {
        return parent is IInvocationOperation inv
            && inv.TargetMethod.ContainingType?.ToDisplayString() == "System.Threading.Interlocked";
    }

    private static bool ReferencesSymbol(IOperation operation, ISymbol target)
    {
        IOperation? current = operation;
        while (current is not null)
        {
            switch (current)
            {
                case ILocalReferenceOperation local:
                    return SymbolEqualityComparer.Default.Equals(local.Local, target);
                case IParameterReferenceOperation param:
                    return SymbolEqualityComparer.Default.Equals(param.Parameter, target);
                case IFieldReferenceOperation field:
                    if (SymbolEqualityComparer.Default.Equals(field.Field.OriginalDefinition, target.OriginalDefinition))
                    {
                        return true;
                    }

                    current = field.Instance;
                    break;
                case IPropertyReferenceOperation prop:
                    current = prop.Instance;
                    break;
                case IArrayElementReferenceOperation elem:
                    current = elem.ArrayReference;
                    break;
                case IConversionOperation conv:
                    current = conv.Operand;
                    break;
                case IParenthesizedOperation paren:
                    current = paren.Operand;
                    break;
                default:
                    return false;
            }
        }

        return false;
    }

    private static void CheckStateArgument(
        OperationAnalysisContext context,
        IOperation value,
        string boundaryName,
        ConcurrentDictionary<ITypeSymbol, bool> cache)
    {
        var type = value.Type;
        if (type is null || !ConcurrencyTypeInspector.IsThreadConfined(type, cache))
        {
            return;
        }

        var name = value switch
        {
            ILocalReferenceOperation local => local.Local.Name,
            IParameterReferenceOperation param => param.Parameter.Name,
            IFieldReferenceOperation field => field.Field.Name,
            _ => value.Syntax.ToString(),
        };

        context.ReportDiagnostic(Diagnostic.Create(
            ThreadConfinedCaptureRule,
            value.Syntax.GetLocation(),
            name,
            type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            boundaryName));
    }

    private static string? GetThreadBoundaryName(IMethodSymbol method)
    {
        var containingType = method.ContainingType;
        if (containingType is null)
        {
            return null;
        }

        string metadataName = ConcurrencyTypeInspector.GetFullMetadataName(containingType.OriginalDefinition);
        return (metadataName, method.Name) switch
        {
            ("System.Threading.Tasks.Task", "Run") => "Task.Run",
            ("System.Threading.Tasks.TaskFactory", "StartNew") => "TaskFactory.StartNew",
            ("System.Threading.Tasks.Parallel", "For") => "Parallel.For",
            ("System.Threading.Tasks.Parallel", "ForEach") => "Parallel.ForEach",
            ("System.Threading.Tasks.Parallel", "ForEachAsync") => "Parallel.ForEachAsync",
            ("System.Threading.Tasks.Parallel", "Invoke") => "Parallel.Invoke",
            ("System.Threading.ThreadPool", "QueueUserWorkItem") => "ThreadPool.QueueUserWorkItem",
            ("System.Threading.ThreadPool", "UnsafeQueueUserWorkItem") => "ThreadPool.UnsafeQueueUserWorkItem",
            ("System.Threading.Channels.ChannelWriter`1", "WriteAsync") => "ChannelWriter.WriteAsync",
            ("System.Threading.Channels.ChannelWriter`1", "TryWrite") => "ChannelWriter.TryWrite",
            _ => null,
        };
    }

    private static bool IsQueueUserWorkItem(IMethodSymbol method)
    {
        return method.ContainingType?.ToDisplayString() == "System.Threading.ThreadPool"
            && (method.Name == "QueueUserWorkItem" || method.Name == "UnsafeQueueUserWorkItem");
    }

    private static bool IsChannelWrite(IMethodSymbol method)
    {
        return method.ContainingType is INamedTypeSymbol named
            && ConcurrencyTypeInspector.GetFullMetadataName(named.OriginalDefinition) == "System.Threading.Channels.ChannelWriter`1"
            && (method.Name == "WriteAsync" || method.Name == "TryWrite");
    }

    private static IOperation UnwrapConversions(IOperation operation)
    {
        var current = operation;
        while (true)
        {
            if (current is IConversionOperation conv)
            {
                current = conv.Operand;
            }
            else if (current is IDelegateCreationOperation del)
            {
                current = del.Target;
            }
            else
            {
                return current;
            }
        }
    }

    private static ITypeSymbol? GetSymbolType(ISymbol symbol) => symbol switch
    {
        ILocalSymbol local => local.Type,
        IParameterSymbol parameter => parameter.Type,
        IFieldSymbol field => field.Type,
        _ => null,
    };
}
