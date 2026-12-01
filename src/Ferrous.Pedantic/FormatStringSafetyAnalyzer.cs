using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0443</c>) enforcing compile-time format-string arity
/// and placeholder safety for <c>string.Format</c> and <c>ILogger.Log*</c> templates
/// (inspired by Rust's compile-time <c>format!</c> macro).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class FormatStringSafetyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for format string / log template placeholder mismatches.</summary>
    public const string DiagnosticId = FerrousDiagnostics.FormatStringMismatch;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly HashSet<string> LoggerMethodNames =
    [
        "LogTrace", "LogDebug", "LogInformation", "LogWarning", "LogError", "LogCritical", "Log",
    ];

    private static readonly DiagnosticDescriptor FormatStringRule = new(
        id: DiagnosticId,
        title: "Format string or log template placeholder mismatch",
        messageFormat: "format string in '{0}()' {1}; help: {2}",
        category: "Reliability",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [FormatStringRule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        var inv = (IInvocationOperation)context.Operation;
        IMethodSymbol method = inv.TargetMethod;

        if (method.ContainingType?.SpecialType == SpecialType.System_String && method.Name == "Format")
        {
            AnalyzeStringFormat(inv, context);
            return;
        }

        if (LoggerMethodNames.Contains(method.Name)
            && method.ContainingType?.ToDisplayString() == "Microsoft.Extensions.Logging.LoggerExtensions")
        {
            AnalyzeLoggerCall(inv, context);
        }
    }

    private static void AnalyzeStringFormat(IInvocationOperation inv, OperationAnalysisContext context)
    {
        IArgumentOperation? formatArg = inv.Arguments.FirstOrDefault(static a => a.Parameter?.Name == "format");
        if (formatArg?.Value.ConstantValue is not { HasValue: true, Value: string format })
        {
            return;
        }

        if (!TryCountFormatArgs(inv, formatArg.Parameter!.Ordinal, out int argCount))
        {
            return;
        }

        if (!TryParseIndexedPlaceholders(format, out HashSet<int> indices, out string? syntaxError))
        {
            Report(context, formatArg.Syntax.GetLocation(), "string.Format", syntaxError!, "escape literal braces as '{{' / '}}' and use valid '{index}' placeholders");
            return;
        }

        if (indices.Count == 0)
        {
            if (argCount > 0)
            {
                Report(context, inv.Syntax.GetLocation(), "string.Format", $"supplies {argCount} unused argument(s) for a format string with no placeholders", "remove the extra arguments or add the missing '{0}' placeholders");
            }

            return;
        }

        int maxIndex = indices.Max();
        if (maxIndex >= argCount)
        {
            Report(context, inv.Syntax.GetLocation(), "string.Format", $"references placeholder '{{{maxIndex}}}' but only {argCount} argument(s) were supplied", $"pass at least {maxIndex + 1} format arguments or fix the placeholder index");
            return;
        }

        for (int i = 0; i < maxIndex; i++)
        {
            if (!indices.Contains(i))
            {
                Report(context, formatArg.Syntax.GetLocation(), "string.Format", $"skips placeholder '{{{i}}}' while referencing '{{{maxIndex}}}'", $"use contiguous placeholder indices 0..{indices.Count - 1} or remove unused arguments");
                return;
            }
        }

        if (argCount > maxIndex + 1)
        {
            Report(context, inv.Syntax.GetLocation(), "string.Format", $"supplies {argCount} argument(s) but format string only uses indices 0..{maxIndex}", "remove the unused trailing arguments or reference them in the format string");
        }
    }

    private static void AnalyzeLoggerCall(IInvocationOperation inv, OperationAnalysisContext context)
    {
        IArgumentOperation? msgArg = inv.Arguments.FirstOrDefault(static a => a.Parameter?.Name == "message");
        if (msgArg?.Value.ConstantValue is not { HasValue: true, Value: string template })
        {
            return;
        }

        IArgumentOperation? argsParam = inv.Arguments.FirstOrDefault(static a => a.Parameter?.Name == "args");
        if (argsParam is null)
        {
            return;
        }

        if (!TryGetParamsArrayLength(argsParam.Value, out int argCount))
        {
            return;
        }

        if (!TryCountNamedPlaceholders(template, out int placeholderCount, out string? syntaxError))
        {
            Report(context, msgArg.Syntax.GetLocation(), inv.TargetMethod.Name, syntaxError!, "escape literal braces as '{{' / '}}' and check placeholder syntax");
            return;
        }

        if (placeholderCount != argCount)
        {
            Report(
                context,
                inv.Syntax.GetLocation(),
                inv.TargetMethod.Name,
                $"has {placeholderCount} template placeholder(s) but {argCount} argument(s) were supplied",
                "match the number of structured log arguments to the '{Name}' placeholders in the message template");
        }
    }

    private static bool TryCountFormatArgs(IInvocationOperation inv, int formatOrdinal, out int count)
    {
        count = 0;
        foreach (IArgumentOperation arg in inv.Arguments)
        {
            if (arg.Parameter is null || arg.Parameter.Ordinal <= formatOrdinal)
            {
                continue;
            }

            if (arg.Parameter.IsParams)
            {
                if (!TryGetParamsArrayLength(arg.Value, out int paramsCount))
                {
                    return false;
                }

                count += paramsCount;
            }
            else
            {
                count++;
            }
        }

        return true;
    }

    private static bool TryGetParamsArrayLength(IOperation value, out int length)
    {
        IOperation current = value;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        if (current is IArrayCreationOperation { Initializer: { } init })
        {
            length = init.ElementValues.Length;
            return true;
        }

        if (current is ICollectionExpressionOperation col)
        {
            length = col.Elements.Length;
            return true;
        }

        length = 0;
        return false;
    }

    private static bool TryParseIndexedPlaceholders(string format, out HashSet<int> indices, out string? error)
    {
        indices = [];
        error = null;
        int i = 0;
        while (i < format.Length)
        {
            char c = format[i];
            if (c == '{')
            {
                if (i + 1 < format.Length && format[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }

                int close = format.IndexOf('}', i + 1);
                if (close < 0)
                {
                    error = "contains an unclosed '{' placeholder";
                    return false;
                }

                string inner = format.Substring(i + 1, close - i - 1);
                int sep = inner.IndexOfAny([',', ':']);
                string idxText = sep >= 0 ? inner.Substring(0, sep) : inner;
                if (!int.TryParse(idxText, out int idx) || idx < 0)
                {
                    error = $"contains invalid placeholder '{{{inner}}}'";
                    return false;
                }

                indices.Add(idx);
                i = close + 1;
                continue;
            }

            if (c == '}')
            {
                if (i + 1 < format.Length && format[i + 1] == '}')
                {
                    i += 2;
                    continue;
                }

                error = "contains an unmatched '}' brace";
                return false;
            }

            i++;
        }

        return true;
    }

    private static bool TryCountNamedPlaceholders(string template, out int count, out string? error)
    {
        count = 0;
        error = null;
        int i = 0;
        while (i < template.Length)
        {
            char c = template[i];
            if (c == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }

                int close = template.IndexOf('}', i + 1);
                if (close < 0)
                {
                    error = "contains an unclosed '{' placeholder";
                    return false;
                }

                if (close == i + 1)
                {
                    error = "contains an empty '{}' placeholder";
                    return false;
                }

                count++;
                i = close + 1;
                continue;
            }

            if (c == '}')
            {
                if (i + 1 < template.Length && template[i + 1] == '}')
                {
                    i += 2;
                    continue;
                }

                error = "contains an unmatched '}' brace";
                return false;
            }

            i++;
        }

        return true;
    }

    private static void Report(
        OperationAnalysisContext context,
        Location location,
        string methodName,
        string detail,
        string help)
    {
        context.ReportDiagnostic(Diagnostic.Create(FormatStringRule, location, methodName, detail, help));
    }
}
