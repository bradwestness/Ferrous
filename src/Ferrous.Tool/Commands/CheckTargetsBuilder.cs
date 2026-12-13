using System.Globalization;
using System.Security;
using System.Text;

namespace Ferrous.Tool.Commands;

internal static class CheckTargetsBuilder
{
    private static readonly string[] BundledAnalyzerNames =
    [
        "Ferrous.Analyzers",
        "Ferrous.Annotations",
        "Ferrous.Ownership",
        "Ferrous.States",
        "Ferrous.Pedantic",
        "Ferrous.Concurrency.Analyzers",
    ];

    private static readonly string[] OptInFerrousRules =
    [
        "FE0435",
    ];

    private static readonly string[] TestRelaxedFerrousRules =
    [
        "FE0401",
        "FE0406",
        "FE0424",
        "FE0426",
        "FE0445",
    ];

    private static readonly string[] CompilerVisibleProperties =
    [
        "IsAotCompatible",
        "PublishAot",
        "IsTrimmable",
        "EnableTrimAnalyzer",
        "EnableAotAnalyzer",
        "FerrousPedantic",
    ];

    public static string BuildInjectionTargetsContent(
        string analyzersDir,
        CheckOptions options,
        string? sarifTempDir,
        string? overrideGlobalConfigPath = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<Project>");

        AppendInjectedProperties(sb, analyzersDir, options, sarifTempDir);
        AppendCompilerVisibleProperties(sb, options);
        AppendAnalyzerInjectionTarget(sb, analyzersDir, options, overrideGlobalConfigPath);

        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    public static string? BuildOverrideGlobalConfigContent(string analyzersDir, CheckOptions options)
    {
        bool relaxToWarning = options.WarnOnly || !string.IsNullOrWhiteSpace(options.BaselinePath);
        bool hasRuleFilter = options.Rules.Count > 0;
        if (!relaxToWarning && !hasRuleFilter)
        {
            return null;
        }

        HashSet<string> knownRules = LoadKnownFerrousRules(analyzersDir);
        bool escalateMatchingToError = options.Pedantic && !relaxToWarning;
        bool overrideTestRelaxation = !options.RelaxTests ||
            (hasRuleFilter && TestRelaxedFerrousRules.Any(r => CheckSarifAnalyzer.MatchesRuleFilter(r, options.Rules)));

        var sb = new StringBuilder();
        sb.AppendLine("is_global = true");
        sb.AppendLine(CultureInfo.InvariantCulture, $"global_level = {(overrideTestRelaxation ? 20 : 5)}");

        foreach (string ruleId in knownRules.OrderBy(static id => id, StringComparer.OrdinalIgnoreCase))
        {
            if (hasRuleFilter && !CheckSarifAnalyzer.MatchesRuleFilter(ruleId, options.Rules))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"dotnet_diagnostic.{ruleId}.severity = none");
            }
            else if (escalateMatchingToError)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"dotnet_diagnostic.{ruleId}.severity = error");
            }
            else if (relaxToWarning)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"dotnet_diagnostic.{ruleId}.severity = warning");
            }
        }

        if (hasRuleFilter)
        {
            foreach (string optInRule in OptInFerrousRules)
            {
                if (!CheckSarifAnalyzer.MatchesRuleFilter(optInRule, options.Rules))
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"dotnet_diagnostic.{optInRule}.severity = none");
                }
            }

            foreach (string token in options.Rules)
            {
                if (IsExactFerrousRuleId(token) && !knownRules.Contains(token))
                {
                    string severity = escalateMatchingToError ? "error" : "warning";
                    sb.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"dotnet_diagnostic.{token.ToUpperInvariant()}.severity = {severity}");
                }
            }
        }

        return sb.ToString();
    }

    internal static string EscapeMsBuildAndXml(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            _ = c switch
            {
                '%' => sb.Append("%25"),
                ';' => sb.Append("%3B"),
                '$' => sb.Append("%24"),
                '@' => sb.Append("%40"),
                '(' => sb.Append("%28"),
                ')' => sb.Append("%29"),
                _ => sb.Append(c),
            };
        }

        return SecurityElement.Escape(sb.ToString()) ?? sb.ToString();
    }

    private static HashSet<string> LoadKnownFerrousRules(string analyzersDir)
    {
        var rules = new HashSet<string>(InitCommand.ErrorRules, StringComparer.OrdinalIgnoreCase);
        string pedanticConfig = Path.Combine(analyzersDir, "Ferrous.Pedantic.globalconfig");
        if (!File.Exists(pedanticConfig))
        {
            return rules;
        }

        const string prefix = "dotnet_diagnostic.";
        const string suffix = ".severity";
        foreach (string rawLine in File.ReadLines(pedanticConfig))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int suffixIdx = line.IndexOf(suffix, prefix.Length, StringComparison.OrdinalIgnoreCase);
            if (suffixIdx > prefix.Length)
            {
                string ruleId = line[prefix.Length..suffixIdx].Trim();
                if (!string.IsNullOrEmpty(ruleId))
                {
                    rules.Add(ruleId);
                }
            }
        }

        return rules;
    }

    private static bool IsExactFerrousRuleId(string token)
        => token.Length == 6 &&
           token.StartsWith("FE", StringComparison.OrdinalIgnoreCase) &&
           char.IsAsciiDigit(token[2]) &&
           char.IsAsciiDigit(token[3]) &&
           char.IsAsciiDigit(token[4]) &&
           char.IsAsciiDigit(token[5]);

    private static void AppendCompilerVisibleProperties(StringBuilder sb, CheckOptions options)
    {
        sb.AppendLine("  <ItemGroup>");
        foreach (string propertyName in CompilerVisibleProperties)
        {
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"    <CompilerVisibleProperty Include=\"{propertyName}\" />");
        }

        if (options.EmbedAttributes)
        {
            sb.AppendLine("    <CompilerVisibleProperty Include=\"FerrousEmbedAttributes\" />");
        }

        sb.AppendLine("  </ItemGroup>");
    }

    private static void AppendInjectedProperties(
        StringBuilder sb,
        string analyzersDir,
        CheckOptions options,
        string? sarifTempDir)
    {
        bool relaxBuildErrors = options.WarnOnly || !string.IsNullOrWhiteSpace(options.BaselinePath);
        if (!options.Pedantic && !relaxBuildErrors && !options.EmbedAttributes && sarifTempDir is null)
        {
            return;
        }

        sb.AppendLine("  <PropertyGroup>");
        if (options.Pedantic)
        {
            sb.AppendLine("    <FerrousPedantic>true</FerrousPedantic>");
        }

        if (relaxBuildErrors)
        {
            sb.AppendLine("    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>");
            sb.AppendLine("    <MSBuildTreatWarningsAsErrors>false</MSBuildTreatWarningsAsErrors>");
            sb.AppendLine("    <CodeAnalysisTreatWarningsAsErrors>false</CodeAnalysisTreatWarningsAsErrors>");
            sb.AppendLine("    <WarningsAsErrors></WarningsAsErrors>");
            string knownIds = string.Join(
                ';',
                LoadKnownFerrousRules(analyzersDir)
                    .Concat(OptInFerrousRules)
                    .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase));
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"    <WarningsNotAsErrors>$(WarningsNotAsErrors);{knownIds}</WarningsNotAsErrors>");
        }

        if (options.EmbedAttributes)
        {
            sb.AppendLine("    <FerrousEmbedAttributes>true</FerrousEmbedAttributes>");
        }

        if (sarifTempDir is not null)
        {
            string escapedDir = EscapeMsBuildAndXml(sarifTempDir);
            string sep = Path.DirectorySeparatorChar.ToString();
            string sarifFilePattern =
                $"$(MSBuildProjectName){CheckSarifAnalyzer.TfmSeparator}$(TargetFramework){CheckSarifAnalyzer.IdSeparator}$([MSBuild]::StableStringHash('$(MSBuildProjectFullPath)')).sarif";
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"    <ErrorLog>{escapedDir}{sep}{sarifFilePattern},version=2.1</ErrorLog>");
        }

        sb.AppendLine("  </PropertyGroup>");
    }

    private static void AppendAnalyzerInjectionTarget(
        StringBuilder sb,
        string analyzersDir,
        CheckOptions options,
        string? overrideGlobalConfigPath)
    {
        bool relaxBuildErrors = options.WarnOnly || !string.IsNullOrWhiteSpace(options.BaselinePath);
        sb.AppendLine("  <Target Name=\"_FerrousInjectAnalyzers\" BeforeTargets=\"CoreCompile\">");
        sb.AppendLine("    <PropertyGroup>");
        sb.AppendLine("      <_FerrousExistingAnalyzers>;@(Analyzer->'%(Filename)');</_FerrousExistingAnalyzers>");
        if (relaxBuildErrors)
        {
            sb.AppendLine("      <TreatWarningsAsErrors>false</TreatWarningsAsErrors>");
            sb.AppendLine("      <CodeAnalysisTreatWarningsAsErrors>false</CodeAnalysisTreatWarningsAsErrors>");
            sb.AppendLine("      <WarningsAsErrors></WarningsAsErrors>");
        }

        sb.AppendLine("    </PropertyGroup>");
        sb.AppendLine("    <ItemGroup>");

        foreach (string analyzerName in BundledAnalyzerNames)
        {
            string dllPath = Path.Combine(analyzersDir, analyzerName + ".dll");
            if (!File.Exists(dllPath))
            {
                continue;
            }

            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"      <Analyzer Include=\"{EscapeMsBuildAndXml(dllPath)}\" Condition=\"!$(_FerrousExistingAnalyzers.Contains(';{analyzerName};'))\" />");
        }

        if (!string.IsNullOrWhiteSpace(overrideGlobalConfigPath))
        {
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"      <EditorConfigFiles Include=\"{EscapeMsBuildAndXml(overrideGlobalConfigPath)}\" />");
        }
        else
        {
            string pedanticConfig = Path.Combine(analyzersDir, "Ferrous.Pedantic.globalconfig");
            if (options.Pedantic && !options.WarnOnly && File.Exists(pedanticConfig))
            {
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"      <EditorConfigFiles Include=\"{EscapeMsBuildAndXml(pedanticConfig)}\" />");
            }
        }

        string testRelaxConfig = Path.Combine(analyzersDir, "Ferrous.Pedantic.TestRelaxation.globalconfig");
        if (options.RelaxTests && File.Exists(testRelaxConfig))
        {
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"      <EditorConfigFiles Include=\"{EscapeMsBuildAndXml(testRelaxConfig)}\" Condition=\"'$(IsTestProject)' == 'true'\" />");
        }

        sb.AppendLine("    </ItemGroup>");
        sb.AppendLine("  </Target>");
    }
}
