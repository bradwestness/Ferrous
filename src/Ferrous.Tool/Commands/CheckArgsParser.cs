using System.Diagnostics.CodeAnalysis;
using Ferrous.Results;

namespace Ferrous.Tool.Commands;

internal static class CheckArgsParser
{
    public static Result<CheckOptions, string> Parse(string[] args)
    {
        var state = new ParseState();

        for (int i = 0; i < args.Length; i++)
        {
            Result<bool, string> step = ParseSingleArg(args, args[i], ref i, state);
            if (step.TryGetErr(out string? error))
            {
                return Result.Err<CheckOptions, string>(error);
            }
        }

        return Result.Ok<CheckOptions, string>(state.Build());
    }

    public static bool RequestsJsonOutput(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--format=json", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (args[i].Equals("--format", StringComparison.OrdinalIgnoreCase) &&
                args.Get(i + 1).TryGetValue(out string? next) &&
                next.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string BuildUsageText()
        => """
           Usage: dotnet fe check [path] [options]

           Options:
             --pedantic, --strict       Escalate Ferrous FE* warnings to build errors
             --warn-only                Prevent warnings/FE* rules from failing the build
             --summary                  Print grouped diagnostic counts by rule and project/TFM
             --baseline <sarif>         Fail only on new diagnostics not in the SARIF baseline
             --rules <prefix|id,...>    Filter to matching rule IDs/prefixes (e.g., FE05,FE0407)
             --format <text|json>       Output format (default: text)
             --sarif <file>             Write merged SARIF 2.1.0 diagnostics to a single file
             --embed-attributes         Inject embedded Ferrous attributes without Ferrous.Core
             -c, --configuration <cfg>  Build configuration (e.g., Debug, Release)
             --no-restore               Skip implicit NuGet restore during dotnet build
             --no-relax-tests           Keep strict rules enabled in test projects
             -h, --help                 Show this help message
           """;

    private static Result<bool, string> ParseSingleArg(string[] args, string rawArg, ref int index, ParseState state)
    {
        (string name, string? inlineValue) = SplitOptionToken(rawArg);

        if (inlineValue is null && TryParseFlagArg(name, state))
        {
            return Result.Ok<bool, string>(true);
        }

        if (name.Equals("--configuration", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("-c", StringComparison.OrdinalIgnoreCase))
        {
            return ReadOptionValue(args, ref index, name, inlineValue, v => state.Configuration = v);
        }

        if (name.Equals("--sarif", StringComparison.OrdinalIgnoreCase))
        {
            return ReadOptionValue(args, ref index, name, inlineValue, v => state.SarifPath = v);
        }

        if (name.Equals("--baseline", StringComparison.OrdinalIgnoreCase))
        {
            return ReadOptionValue(args, ref index, name, inlineValue, v => state.BaselinePath = v);
        }

        if (name.Equals("--rules", StringComparison.OrdinalIgnoreCase))
        {
            return ParseRulesArg(args, ref index, inlineValue, state);
        }

        if (name.Equals("--format", StringComparison.OrdinalIgnoreCase))
        {
            return ParseFormatArg(args, ref index, inlineValue, state);
        }

        if (rawArg.StartsWith('-'))
        {
            return Result.Err<bool, string>($"Unknown option '{rawArg}'. Run 'dotnet fe check --help' for usage.");
        }

        if (state.TargetPath is not null)
        {
            return Result.Err<bool, string>(
                $"Unexpected extra target path '{rawArg}' (target '{state.TargetPath}' was already specified).");
        }

        state.TargetPath = rawArg;
        return Result.Ok<bool, string>(true);
    }

    private static (string Name, string? InlineValue) SplitOptionToken(string arg)
    {
        if (!arg.StartsWith('-'))
        {
            return (arg, null);
        }

        int eq = arg.IndexOf('=');
        return eq > 0 ? (arg[..eq], arg[(eq + 1)..]) : (arg, null);
    }

    private static bool TryParseFlagArg(string arg, ParseState state)
    {
        if (arg.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
            arg.Equals("--help", StringComparison.OrdinalIgnoreCase))
        {
            state.ShowHelp = true;
            return true;
        }

        if (arg.Equals("--pedantic", StringComparison.OrdinalIgnoreCase) ||
            arg.Equals("--strict", StringComparison.OrdinalIgnoreCase))
        {
            state.Pedantic = true;
            return true;
        }

        if (arg.Equals("--warn-only", StringComparison.OrdinalIgnoreCase))
        {
            state.WarnOnly = true;
            return true;
        }

        if (arg.Equals("--embed-attributes", StringComparison.OrdinalIgnoreCase))
        {
            state.EmbedAttributes = true;
            return true;
        }

        if (arg.Equals("--no-restore", StringComparison.OrdinalIgnoreCase))
        {
            state.NoRestore = true;
            return true;
        }

        if (arg.Equals("--no-relax-tests", StringComparison.OrdinalIgnoreCase))
        {
            state.RelaxTests = false;
            return true;
        }

        if (arg.Equals("--summary", StringComparison.OrdinalIgnoreCase))
        {
            state.Summary = true;
            return true;
        }

        return false;
    }

    private static Result<bool, string> ReadOptionValue(
        string[] args,
        ref int index,
        string optionName,
        string? inlineValue,
        Action<string> assign)
    {
        if (!TryConsumeOptionValue(args, ref index, inlineValue, out string? value))
        {
            return Result.Err<bool, string>($"Option '{optionName}' requires a value.");
        }

        assign(value);
        return Result.Ok<bool, string>(true);
    }

    private static Result<bool, string> ParseRulesArg(
        string[] args,
        ref int index,
        string? inlineValue,
        ParseState state)
    {
        if (!TryConsumeOptionValue(args, ref index, inlineValue, out string? raw))
        {
            return Result.Err<bool, string>(
                "Option '--rules' requires a comma-separated list of rule IDs or prefixes (e.g., --rules FE05,FE0407).");
        }

        int added = 0;
        foreach (string piece in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string normalized = piece.All(static c => c == '*') ? "*" : piece.TrimEnd('*').Trim();
            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            if (state.RuleSet.Add(normalized))
            {
                state.Rules.Add(normalized);
            }

            added++;
        }

        return added > 0
            ? Result.Ok<bool, string>(true)
            : Result.Err<bool, string>("Option '--rules' did not contain any valid rule IDs or prefixes.");
    }

    private static Result<bool, string> ParseFormatArg(
        string[] args,
        ref int index,
        string? inlineValue,
        ParseState state)
    {
        if (!TryConsumeOptionValue(args, ref index, inlineValue, out string? value))
        {
            return Result.Err<bool, string>("Option '--format' requires a value ('text' or 'json').");
        }

        if (value.Equals("text", StringComparison.OrdinalIgnoreCase))
        {
            state.Format = CheckOutputFormat.Text;
            return Result.Ok<bool, string>(true);
        }

        if (value.Equals("json", StringComparison.OrdinalIgnoreCase))
        {
            state.Format = CheckOutputFormat.Json;
            return Result.Ok<bool, string>(true);
        }

        return Result.Err<bool, string>($"Unsupported --format '{value}'. Expected 'text' or 'json'.");
    }

    private static bool TryConsumeOptionValue(
        string[] args,
        ref int index,
        string? inlineValue,
        [NotNullWhen(true)] out string? value)
    {
        if (inlineValue is not null)
        {
            if (string.IsNullOrWhiteSpace(inlineValue) || inlineValue.StartsWith('-'))
            {
                value = null;
                return false;
            }

            value = inlineValue;
            return true;
        }

        int nextIndex = index + 1;
        if (!args.Get(nextIndex).TryGetValue(out string? next) ||
            string.IsNullOrWhiteSpace(next) ||
            next.StartsWith('-'))
        {
            value = null;
            return false;
        }

        index = nextIndex;
        value = next;
        return true;
    }

    private sealed class ParseState
    {
        public string? TargetPath { get; set; }

        public bool Pedantic { get; set; }

        public bool WarnOnly { get; set; }

        public bool EmbedAttributes { get; set; }

        public bool NoRestore { get; set; }

        public bool RelaxTests { get; set; } = true;

        public string? Configuration { get; set; }

        public string? SarifPath { get; set; }

        public bool Summary { get; set; }

        public string? BaselinePath { get; set; }

        public List<string> Rules { get; } = [];

        public HashSet<string> RuleSet { get; } = new(StringComparer.OrdinalIgnoreCase);

        public CheckOutputFormat Format { get; set; } = CheckOutputFormat.Text;

        public bool ShowHelp { get; set; }

        public CheckOptions Build()
            => new(
                TargetPath: TargetPath ?? Directory.GetCurrentDirectory(),
                Pedantic: Pedantic,
                WarnOnly: WarnOnly,
                EmbedAttributes: EmbedAttributes,
                NoRestore: NoRestore,
                RelaxTests: RelaxTests,
                Configuration: Configuration,
                SarifPath: SarifPath,
                Summary: Summary,
                BaselinePath: BaselinePath,
                Rules: Rules,
                Format: Format,
                ShowHelp: ShowHelp);
    }
}
