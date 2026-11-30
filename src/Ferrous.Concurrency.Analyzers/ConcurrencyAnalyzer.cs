using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Concurrency.Analyzers;

/// <summary>
/// Roslyn analyzer enforcing Rust-inspired concurrency safety:
/// <list type="bullet">
///   <item><description><c>FE0500</c>: Thread-confined (<c>!Send</c>) value captured across a thread boundary.</description></item>
///   <item><description><c>FE0501</c>: Unsynchronized mutable static field (<c>static mut</c>).</description></item>
/// </list>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ConcurrencyAnalyzer : DiagnosticAnalyzer
{
    private const string ThreadConfinedAttributeFullName = "Ferrous.ThreadConfinedAttribute";
    private const string HelpUri = "https://github.com/bradwestness/Ferrous/wiki/Concurrency-Analyzers";

    private static readonly ImmutableHashSet<string> ThreadUnsafeTypes = ImmutableHashSet.Create(
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.Queue`1",
        "System.Collections.Generic.Stack`1",
        "System.Collections.Generic.LinkedList`1",
        "System.Collections.Generic.SortedDictionary`2",
        "System.Collections.Generic.SortedSet`1",
        "System.Text.StringBuilder",
        "Microsoft.EntityFrameworkCore.DbContext");

    /// <summary>FE0500: Thread-confined value captured across a thread boundary.</summary>
    public static readonly DiagnosticDescriptor ThreadConfinedCaptureRule = new(
        id: "FE0500",
        title: "Thread-confined value captured across thread boundary",
        messageFormat: "cannot send thread-confined value '{0}' of type '{1}' across thread boundary '{2}'; help: wrap it in 'Mutex<T>' / 'AsyncMutex<T>', use a thread-safe collection, or copy immutable data before dispatching",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri);

    /// <summary>FE0501: Unsynchronized mutable static field.</summary>
    public static readonly DiagnosticDescriptor MutableStaticFieldRule = new(
        id: "FE0501",
        title: "Mutable static field is not thread-safe",
        messageFormat: "mutable static field '{0}' of type '{1}' is not thread-safe; help: make it 'readonly' with an immutable type, wrap it in 'Mutex<T>' / 'Concurrent*', or mark it '[ThreadStatic]'",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(ThreadConfinedCaptureRule, MutableStaticFieldRule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
        context.RegisterOperationAction(AnalyzeObjectCreation, OperationKind.ObjectCreation);
        context.RegisterSymbolAction(AnalyzeField, SymbolKind.Field);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        var boundaryName = GetThreadBoundaryName(method);
        if (boundaryName is null)
        {
            return;
        }

        var checkStateArg = IsQueueUserWorkItem(method);
        foreach (var arg in invocation.Arguments)
        {
            var value = UnwrapConversions(arg.Value);
            if (value is IAnonymousFunctionOperation lambda)
            {
                CheckLambdaCaptures(context, lambda, boundaryName);
            }
            else if (value is IArrayCreationOperation { Initializer: not null } arrayCreation)
            {
                foreach (var element in arrayCreation.Initializer.ElementValues)
                {
                    if (UnwrapConversions(element) is IAnonymousFunctionOperation elementLambda)
                    {
                        CheckLambdaCaptures(context, elementLambda, boundaryName);
                    }
                }
            }
            else if (checkStateArg && arg.Parameter?.Name == "state")
            {
                CheckStateArgument(context, value, boundaryName);
            }
        }
    }

    private static void AnalyzeObjectCreation(OperationAnalysisContext context)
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
                CheckLambdaCaptures(context, lambda, "new Thread(...)");
            }
        }
    }

    private static void AnalyzeField(SymbolAnalysisContext context)
    {
        var field = (IFieldSymbol)context.Symbol;
        if (!field.IsStatic || field.IsConst || field.IsImplicitlyDeclared)
        {
            return;
        }

        if (HasAttribute(field, "System.ThreadStaticAttribute"))
        {
            return;
        }

        var isUnsafe = !field.IsReadOnly || IsMutableCollectionOrArray(field.Type);
        if (!isUnsafe)
        {
            return;
        }

        var location = field.Locations.Length > 0 ? field.Locations[0] : Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            MutableStaticFieldRule,
            location,
            field.Name,
            field.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static void CheckLambdaCaptures(
        OperationAnalysisContext context,
        IAnonymousFunctionOperation lambda,
        string boundaryName)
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

        var reported = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var captured in dataFlow.CapturedInside)
        {
            if (!reported.Add(captured))
            {
                continue;
            }

            var capturedType = GetSymbolType(captured);
            if (capturedType is not null && IsThreadConfined(capturedType))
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

    private static void CheckStateArgument(
        OperationAnalysisContext context,
        IOperation value,
        string boundaryName)
    {
        var type = value.Type;
        if (type is null || !IsThreadConfined(type))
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
        var typeName = method.ContainingType?.ToDisplayString();
        return (typeName, method.Name) switch
        {
            ("System.Threading.Tasks.Task", "Run") => "Task.Run",
            ("System.Threading.Tasks.Parallel", "For") => "Parallel.For",
            ("System.Threading.Tasks.Parallel", "ForEach") => "Parallel.ForEach",
            ("System.Threading.Tasks.Parallel", "ForEachAsync") => "Parallel.ForEachAsync",
            ("System.Threading.Tasks.Parallel", "Invoke") => "Parallel.Invoke",
            ("System.Threading.ThreadPool", "QueueUserWorkItem") => "ThreadPool.QueueUserWorkItem",
            ("System.Threading.ThreadPool", "UnsafeQueueUserWorkItem") => "ThreadPool.UnsafeQueueUserWorkItem",
            _ => null,
        };
    }

    private static bool IsQueueUserWorkItem(IMethodSymbol method)
    {
        return method.ContainingType?.ToDisplayString() == "System.Threading.ThreadPool"
            && (method.Name == "QueueUserWorkItem" || method.Name == "UnsafeQueueUserWorkItem");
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

    private static bool IsThreadConfined(ITypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (HasAttribute(current, ThreadConfinedAttributeFullName))
            {
                return true;
            }

            if (IsKnownThreadUnsafeType(current))
            {
                return true;
            }
        }

        foreach (var iface in type.AllInterfaces)
        {
            if (HasAttribute(iface, ThreadConfinedAttributeFullName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMutableCollectionOrArray(ITypeSymbol type)
    {
        return type is IArrayTypeSymbol || IsKnownThreadUnsafeType(type);
    }

    private static bool IsKnownThreadUnsafeType(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        var metadataName = GetFullMetadataName(named.OriginalDefinition);
        return ThreadUnsafeTypes.Contains(metadataName);
    }

    private static string GetFullMetadataName(INamedTypeSymbol symbol)
    {
        var ns = symbol.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace)
        {
            return symbol.MetadataName;
        }

        return ns.ToDisplayString() + "." + symbol.MetadataName;
    }

    private static bool HasAttribute(ISymbol symbol, string fullName)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == fullName)
            {
                return true;
            }
        }

        return false;
    }
}
