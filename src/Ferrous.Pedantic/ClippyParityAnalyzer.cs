using System.Collections.Immutable;
using Ferrous.Pedantic.Checkers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Clippy-parity pedantic Roslyn diagnostic analyzer (<c>FE0423</c>–<c>FE0427</c>):
/// oversized <c>[DiscriminatedUnion]</c> structs, <c>NotImplementedException</c> stubs,
/// needless collection materializations, stray <c>Console.Write*</c> in libraries,
/// and unnecessary <c>.Unwrap()</c> inside <c>IsOk</c>/<c>IsSome</c> guards.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ClippyParityAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for oversized inline <c>[DiscriminatedUnion]</c> structs.</summary>
    public const string LargeUnionVariantDiagnosticId = FerrousDiagnostics.LargeUnionVariant;

    /// <summary>Diagnostic ID for <c>throw new NotImplementedException()</c> stubs in production code.</summary>
    public const string UnimplementedStubDiagnosticId = FerrousDiagnostics.NotImplementedStub;

    /// <summary>Diagnostic ID for needless <c>.ToList()</c>/<c>.ToArray()</c> or <c>.Count() &gt; 0</c> materializations.</summary>
    public const string NeedlessCollectDiagnosticId = FerrousDiagnostics.NeedlessCollectionAllocation;

    /// <summary>Diagnostic ID for stray <c>Console.Write*</c> calls in class libraries.</summary>
    public const string PrintStdoutInLibraryDiagnosticId = FerrousDiagnostics.ConsoleWriteInLibrary;

    /// <summary>Diagnostic ID for calling <c>.Unwrap()</c> inside an <c>IsOk</c>/<c>IsSome</c>/<c>IsErr</c> guard.</summary>
    public const string UnnecessaryUnwrapDiagnosticId = FerrousDiagnostics.UnnecessaryUnwrap;

    private const int LargeUnionFieldThreshold = 8;
    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor LargeUnionVariantRule = new(
        id: LargeUnionVariantDiagnosticId,
        title: "Oversized inline [DiscriminatedUnion] struct",
        messageFormat: "discriminated union struct '{0}' stores {1} inline payload fields across variants; help: switch to 'abstract partial record' or box large variant payloads",
        category: "Performance",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor UnimplementedStubRule = new(
        id: UnimplementedStubDiagnosticId,
        title: "Avoid NotImplementedException stubs in production code",
        messageFormat: "'throw new NotImplementedException()' left in '{0}()'; help: implement the behavior or return a typed error via 'Result<T, TError>'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor NeedlessCollectRule = new(
        id: NeedlessCollectDiagnosticId,
        title: "Avoid needless collection materialization",
        messageFormat: "needless collection allocation via '{0}'; help: {1}",
        category: "Performance",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor PrintStdoutInLibraryRule = new(
        id: PrintStdoutInLibraryDiagnosticId,
        title: "Avoid Console.Write* calls in class libraries",
        messageFormat: "stray '{0}' call in class library assembly; help: remove debug stdout output or inject an 'ILogger' / 'TextWriter'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor UnnecessaryUnwrapRule = new(
        id: UnnecessaryUnwrapDiagnosticId,
        title: "Avoid calling Unwrap() inside an IsOk/IsSome/IsErr guard",
        messageFormat: "calling '{0}.{1}()' after checking '{0}.{2}' can be simplified; help: use '{0}.{3}' to extract the value safely without unwrapping",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [
        LargeUnionVariantRule,
        UnimplementedStubRule,
        NeedlessCollectRule,
        PrintStdoutInLibraryRule,
        UnnecessaryUnwrapRule,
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
            INamedTypeSymbol? unionAttr = compilation.GetTypeByMetadataName("Ferrous.DiscriminatedUnionAttribute");
            INamedTypeSymbol? notImplEx = compilation.GetTypeByMetadataName("System.NotImplementedException");
            INamedTypeSymbol? resultType = compilation.GetTypeByMetadataName("Ferrous.Results.Result`2");
            INamedTypeSymbol? optionType = compilation.GetTypeByMetadataName("Ferrous.Results.Option`1");
            bool isLibrary = compilation.Options.OutputKind == OutputKind.DynamicallyLinkedLibrary;

            if (unionAttr is not null)
            {
                compilationContext.RegisterSymbolAction(
                    symContext => AnalyzeUnionSize(symContext, unionAttr),
                    SymbolKind.NamedType);
            }

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeThrow(opContext, notImplEx),
                OperationKind.Throw);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeInvocation(opContext, isLibrary, resultType, optionType),
                OperationKind.Invocation);

            compilationContext.RegisterOperationAction(
                AnalyzePropertyReference,
                OperationKind.PropertyReference);

            compilationContext.RegisterOperationAction(
                AnalyzeBinary,
                OperationKind.Binary);
        });
    }

    private static void AnalyzeUnionSize(SymbolAnalysisContext context, INamedTypeSymbol unionAttr)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (!type.IsValueType || !PedanticSymbolHelpers.HasAttribute(type, unionAttr))
        {
            return;
        }

        int totalPayloadFields = 0;
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IMethodSymbol m
                && m.IsStatic
                && m.IsPartialDefinition
                && SymbolEqualityComparer.Default.Equals(m.ReturnType, type))
            {
                totalPayloadFields += m.Parameters.Length;
            }
        }

        if (totalPayloadFields > LargeUnionFieldThreshold)
        {
            Location loc = type.Locations.Length > 0 ? type.Locations[0] : Location.None;
            context.ReportDiagnostic(Diagnostic.Create(LargeUnionVariantRule, loc, type.Name, totalPayloadFields));
        }
    }

    private static void AnalyzeThrow(OperationAnalysisContext context, INamedTypeSymbol? notImplEx)
    {
        if (notImplEx is null)
        {
            return;
        }

        var throwOp = (IThrowOperation)context.Operation;
        IOperation? exOp = throwOp.Exception;
        while (exOp is IConversionOperation conv)
        {
            exOp = conv.Operand;
        }

        if (exOp?.Type is INamedTypeSymbol exType
            && SymbolEqualityComparer.Default.Equals(exType, notImplEx))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                UnimplementedStubRule,
                throwOp.Syntax.GetLocation(),
                context.ContainingSymbol.Name));
        }
    }

    private static void AnalyzeInvocation(
        OperationAnalysisContext context,
        bool isLibrary,
        INamedTypeSymbol? resultType,
        INamedTypeSymbol? optionType)
    {
        var inv = (IInvocationOperation)context.Operation;
        IMethodSymbol method = inv.TargetMethod;
        string? containingType = method.ContainingType?.ToDisplayString();

        // FE0426: Console.Write / Console.WriteLine in class libraries
        if (isLibrary && containingType == "System.Console" && method.Name is "Write" or "WriteLine")
        {
            context.ReportDiagnostic(Diagnostic.Create(
                PrintStdoutInLibraryRule,
                inv.Syntax.GetLocation(),
                $"Console.{method.Name}()"));
            return;
        }

        // FE0425: .ToList().Any() / .ToArray().Any() / .ToList().Count()
        if (containingType == "System.Linq.Enumerable"
            && method.Name is "Any" or "Count"
            && inv.Arguments.Length >= 1
            && IsMaterializingCall(inv.Arguments[0].Value, out string? matName))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                NeedlessCollectRule,
                inv.Syntax.GetLocation(),
                $"{matName}().{method.Name}()",
                $"call '.{method.Name}()' directly without materializing with '.{matName}()'"));
            return;
        }

        // FE0427: .Unwrap() / .UnwrapErr() inside if (x.IsOk / x.IsSome / x.IsErr)
        if (method.Name is "Unwrap" or "UnwrapErr"
            && inv.Instance is not null
            && method.ContainingType is INamedTypeSymbol targetType
            && (SymbolEqualityComparer.Default.Equals(targetType.OriginalDefinition, resultType)
                || SymbolEqualityComparer.Default.Equals(targetType.OriginalDefinition, optionType)))
        {
            CheckGuardedUnwrap(context, inv, method.Name);
        }
    }

    private static void AnalyzePropertyReference(OperationAnalysisContext context)
    {
        var propRef = (IPropertyReferenceOperation)context.Operation;
        if (propRef.Property.Name is "Count" or "Length"
            && propRef.Instance is not null
            && IsMaterializingCall(propRef.Instance, out string? matName))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                NeedlessCollectRule,
                propRef.Syntax.GetLocation(),
                $"{matName}().{propRef.Property.Name}",
                $"use '.Count()' directly instead of materializing with '.{matName}()'"));
        }
    }

    private static void AnalyzeBinary(OperationAnalysisContext context)
    {
        var binary = (IBinaryOperation)context.Operation;
        if (binary.OperatorKind == BinaryOperatorKind.GreaterThan
            && binary.RightOperand.ConstantValue is { HasValue: true, Value: 0 }
            && binary.LeftOperand is IInvocationOperation countCall
            && countCall.TargetMethod.Name == "Count"
            && countCall.TargetMethod.ContainingType?.ToDisplayString() == "System.Linq.Enumerable"
            && countCall.Arguments.Length == 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                NeedlessCollectRule,
                binary.Syntax.GetLocation(),
                "Count() > 0",
                "use '.Any()' to stop at the first element without enumerating the full sequence"));
        }
    }

    private static bool IsMaterializingCall(IOperation op, out string? methodName)
    {
        while (op is IConversionOperation conv)
        {
            op = conv.Operand;
        }

        if (op is IInvocationOperation inv
            && inv.TargetMethod.Name is "ToList" or "ToArray"
            && inv.TargetMethod.ContainingType?.ToDisplayString() == "System.Linq.Enumerable")
        {
            methodName = inv.TargetMethod.Name;
            return true;
        }

        methodName = null;
        return false;
    }

    private static void CheckGuardedUnwrap(OperationAnalysisContext context, IInvocationOperation inv, string unwrapName)
    {
        ISymbol? targetSym = TryGetSymbol(inv.Instance!);
        if (targetSym is null)
        {
            return;
        }

        for (IOperation? cur = inv.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is IConditionalOperation cond && IsDescendantOf(inv, cond.WhenTrue))
            {
                if (ConditionChecksGuardProperty(cond.Condition, targetSym, unwrapName, out string? guardProp, out string? suggestion))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        UnnecessaryUnwrapRule,
                        inv.Syntax.GetLocation(),
                        targetSym.Name,
                        unwrapName,
                        guardProp!,
                        suggestion!));
                    return;
                }
            }
        }
    }

    private static bool ConditionChecksGuardProperty(
        IOperation condition,
        ISymbol targetSym,
        string unwrapName,
        out string? guardProp,
        out string? suggestion)
    {
        if (condition is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } andOp)
        {
            if (ConditionChecksGuardProperty(andOp.LeftOperand, targetSym, unwrapName, out guardProp, out suggestion))
            {
                return true;
            }

            return ConditionChecksGuardProperty(andOp.RightOperand, targetSym, unwrapName, out guardProp, out suggestion);
        }

        if (condition is IPropertyReferenceOperation propRef
            && propRef.Instance is not null
            && SymbolEqualityComparer.Default.Equals(TryGetSymbol(propRef.Instance), targetSym))
        {
            if (unwrapName == "Unwrap" && propRef.Property.Name == "IsOk")
            {
                guardProp = "IsOk";
                suggestion = "TryGetOk(out var value)";
                return true;
            }

            if (unwrapName == "Unwrap" && propRef.Property.Name == "IsSome")
            {
                guardProp = "IsSome";
                suggestion = "TryGetValue(out var value)";
                return true;
            }

            if (unwrapName == "UnwrapErr" && propRef.Property.Name == "IsErr")
            {
                guardProp = "IsErr";
                suggestion = "TryGetErr(out var error)";
                return true;
            }
        }

        guardProp = null;
        suggestion = null;
        return false;
    }

    private static ISymbol? TryGetSymbol(IOperation op)
    {
        while (op is IConversionOperation conv)
        {
            op = conv.Operand;
        }

        return op switch
        {
            ILocalReferenceOperation l => l.Local,
            IParameterReferenceOperation p => p.Parameter,
            IFieldReferenceOperation f => f.Field,
            _ => null,
        };
    }

    private static bool IsDescendantOf(IOperation node, IOperation ancestor)
    {
        for (IOperation? cur = node; cur is not null; cur = cur.Parent)
        {
            if (cur == ancestor)
            {
                return true;
            }
        }

        return false;
    }
}
