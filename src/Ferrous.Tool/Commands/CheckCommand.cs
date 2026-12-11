using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ferrous.Results;

namespace Ferrous.Tool.Commands;

internal sealed record CheckOptions(
    string TargetPath,
    bool Pedantic,
    bool WarnOnly,
    bool EmbedAttributes,
    bool NoRestore,
    bool RelaxTests,
    string? Configuration,
    string? SarifPath);

internal static class CheckCommand
{
    private static readonly JsonSerializerOptions SarifJsonOptions = new() { WriteIndented = true };

    private static readonly string[] BundledAnalyzerNames =
    [
        "Ferrous.Analyzers",
        "Ferrous.Annotations",
        "Ferrous.Ownership",
        "Ferrous.States",
        "Ferrous.Pedantic",
        "Ferrous.Concurrency.Analyzers",
    ];

    public static Result<string, string> Run(string[] args)
    {
        CheckOptions options = ParseArgs(args);

        if (!File.Exists(options.TargetPath) && !Directory.Exists(options.TargetPath))
        {
            return Result.Err<string, string>($"Path '{options.TargetPath}' does not exist.");
        }

        string analyzersDir = Path.Combine(AppContext.BaseDirectory, "analyzers");
        if (!Directory.Exists(analyzersDir))
        {
            return Result.Err<string, string>(
                $"Bundled Ferrous analyzers were not found at '{analyzersDir}'. Reinstall or rebuild Ferrous.Tool.");
        }

        string targetsPath = Path.Combine(
            Path.GetTempPath(),
            $"ferrous-check-{Guid.NewGuid():N}.targets");

        string? warnOnlyConfigPath = options.WarnOnly
            ? Path.Combine(Path.GetTempPath(), $"ferrous-warn-only-{Guid.NewGuid():N}.globalconfig")
            : null;

        string? sarifTempDir = string.IsNullOrWhiteSpace(options.SarifPath)
            ? null
            : Path.Combine(Path.GetTempPath(), $"ferrous-sarif-{Guid.NewGuid():N}");

        try
        {
            if (sarifTempDir is not null)
            {
                Directory.CreateDirectory(sarifTempDir);
            }

            if (warnOnlyConfigPath is not null)
            {
                File.WriteAllText(warnOnlyConfigPath, BuildWarnOnlyGlobalConfigContent());
            }

            string targetsXml = BuildInjectionTargetsContent(analyzersDir, options, sarifTempDir, warnOnlyConfigPath);
            File.WriteAllText(targetsPath, targetsXml);

            (bool success, string output) = ExecuteDotnetBuild(options, targetsPath);

            if (sarifTempDir is not null && !string.IsNullOrWhiteSpace(options.SarifPath))
            {
                MergeSarifFiles(sarifTempDir, Path.GetFullPath(options.SarifPath));
            }

            return success
                ? Result.Ok<string, string>(output)
                : Result.Err<string, string>(output);
        }
        finally
        {
            if (File.Exists(targetsPath))
            {
                File.Delete(targetsPath);
            }

            if (warnOnlyConfigPath is not null && File.Exists(warnOnlyConfigPath))
            {
                File.Delete(warnOnlyConfigPath);
            }

            if (sarifTempDir is not null && Directory.Exists(sarifTempDir))
            {
                Directory.Delete(sarifTempDir, recursive: true);
            }
        }
    }

    internal static CheckOptions ParseArgs(string[] args)
    {
        string? targetPath = null;
        bool pedantic = false;
        bool warnOnly = false;
        bool embedAttributes = false;
        bool noRestore = false;
        bool relaxTests = true;
        string? configuration = null;
        string? sarifPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--pedantic", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--strict", StringComparison.OrdinalIgnoreCase))
            {
                pedantic = true;
            }
            else if (arg.Equals("--warn-only", StringComparison.OrdinalIgnoreCase))
            {
                warnOnly = true;
            }
            else if (arg.Equals("--embed-attributes", StringComparison.OrdinalIgnoreCase))
            {
                embedAttributes = true;
            }
            else if (arg.Equals("--no-restore", StringComparison.OrdinalIgnoreCase))
            {
                noRestore = true;
            }
            else if (arg.Equals("--no-relax-tests", StringComparison.OrdinalIgnoreCase))
            {
                relaxTests = false;
            }
            else if ((arg.Equals("--configuration", StringComparison.OrdinalIgnoreCase) ||
                      arg.Equals("-c", StringComparison.OrdinalIgnoreCase)) &&
                     i + 1 < args.Length)
            {
                configuration = args[++i];
            }
            else if (arg.Equals("--sarif", StringComparison.OrdinalIgnoreCase) &&
                     i + 1 < args.Length)
            {
                sarifPath = args[++i];
            }
            else if (!arg.StartsWith('-') && targetPath is null)
            {
                targetPath = arg;
            }
        }

        return new CheckOptions(
            TargetPath: targetPath ?? Directory.GetCurrentDirectory(),
            Pedantic: pedantic,
            WarnOnly: warnOnly,
            EmbedAttributes: embedAttributes,
            NoRestore: noRestore,
            RelaxTests: relaxTests,
            Configuration: configuration,
            SarifPath: sarifPath);
    }

    internal static string BuildInjectionTargetsContent(
        string analyzersDir,
        CheckOptions options,
        string? sarifTempDir,
        string? warnOnlyConfigPath = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<Project>");

        AppendInjectedProperties(sb, options, sarifTempDir);

        if (options.EmbedAttributes)
        {
            sb.AppendLine("  <ItemGroup>");
            sb.AppendLine("    <CompilerVisibleProperty Include=\"FerrousEmbedAttributes\" />");
            sb.AppendLine("  </ItemGroup>");
        }

        AppendAnalyzerInjectionTarget(sb, analyzersDir, options, warnOnlyConfigPath);

        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    internal static string BuildWarnOnlyGlobalConfigContent()
    {
        var sb = new StringBuilder();
        sb.AppendLine("is_global = true");
        sb.AppendLine("global_level = 100");
        foreach (string id in InitCommand.ErrorRules)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"dotnet_diagnostic.{id}.severity = warning");
        }

        return sb.ToString();
    }

    internal static List<string> BuildDotnetArguments(CheckOptions options, string targetsPath)
    {
        List<string> args = ["build"];

        if (File.Exists(options.TargetPath))
        {
            args.Add(Path.GetFullPath(options.TargetPath));
        }

        args.Add("--no-incremental");
        args.Add($"-p:CustomAfterMicrosoftCommonTargets={targetsPath}");

        if (options.NoRestore)
        {
            args.Add("--no-restore");
        }

        if (!string.IsNullOrWhiteSpace(options.Configuration))
        {
            args.Add("-c");
            args.Add(options.Configuration);
        }

        return args;
    }

    internal static void MergeSarifFiles(string sarifTempDir, string outputPath)
    {
        var mergedRuns = new JsonArray();
        string[] files = [.. Directory.EnumerateFiles(sarifTempDir, "*.sarif").OrderBy(static p => p, StringComparer.Ordinal)];

        foreach (string file in files)
        {
            JsonNode? parsed = JsonNode.Parse(File.ReadAllText(file));
            if (parsed?["runs"] is not JsonArray runs)
            {
                continue;
            }

            foreach (JsonNode? run in runs)
            {
                if (run is not null)
                {
                    mergedRuns.Add(run.DeepClone());
                }
            }
        }

        var root = new JsonObject
        {
            ["$schema"] = "https://json.schemastore.org/sarif-2.1.0.json",
            ["version"] = "2.1.0",
            ["runs"] = mergedRuns,
        };

        string? parentDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        File.WriteAllText(outputPath, root.ToJsonString(SarifJsonOptions));
    }

    private static void AppendInjectedProperties(
        StringBuilder sb,
        CheckOptions options,
        string? sarifTempDir)
    {
        bool emitPedantic = options.Pedantic && !options.WarnOnly;
        if (!emitPedantic && !options.WarnOnly && !options.EmbedAttributes && sarifTempDir is null)
        {
            return;
        }

        sb.AppendLine("  <PropertyGroup>");
        if (emitPedantic)
        {
            sb.AppendLine("    <FerrousPedantic>true</FerrousPedantic>");
        }

        if (options.WarnOnly)
        {
            sb.AppendLine("    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>");
            sb.AppendLine("    <MSBuildTreatWarningsAsErrors>false</MSBuildTreatWarningsAsErrors>");
        }

        if (options.EmbedAttributes)
        {
            sb.AppendLine("    <FerrousEmbedAttributes>true</FerrousEmbedAttributes>");
        }

        if (sarifTempDir is not null)
        {
            string sarifPattern = Path.Combine(sarifTempDir, "$(MSBuildProjectName).$(TargetFramework).sarif");
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"    <ErrorLog>{EscapeXml(sarifPattern)},version=2.1</ErrorLog>");
        }

        sb.AppendLine("  </PropertyGroup>");
    }

    private static void AppendAnalyzerInjectionTarget(StringBuilder sb, string analyzersDir, CheckOptions options, string? warnOnlyConfigPath)
    {
        sb.AppendLine("  <Target Name=\"_FerrousInjectAnalyzers\" BeforeTargets=\"CoreCompile\">");
        sb.AppendLine("    <PropertyGroup>");
        sb.AppendLine("      <_FerrousExistingAnalyzers>;@(Analyzer->'%(Filename)');</_FerrousExistingAnalyzers>");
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
                $"      <Analyzer Include=\"{EscapeXml(dllPath)}\" Condition=\"!$(_FerrousExistingAnalyzers.Contains(';{analyzerName};'))\" />");
        }

        string pedanticConfig = Path.Combine(analyzersDir, "Ferrous.Pedantic.globalconfig");
        if (options.Pedantic && !options.WarnOnly && File.Exists(pedanticConfig))
        {
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"      <EditorConfigFiles Include=\"{EscapeXml(pedanticConfig)}\" />");
        }

        string testRelaxConfig = Path.Combine(analyzersDir, "Ferrous.Pedantic.TestRelaxation.globalconfig");
        if (options.RelaxTests && File.Exists(testRelaxConfig))
        {
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"      <EditorConfigFiles Include=\"{EscapeXml(testRelaxConfig)}\" Condition=\"'$(IsTestProject)' == 'true'\" />");
        }

        if (options.WarnOnly && !string.IsNullOrWhiteSpace(warnOnlyConfigPath))
        {
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"      <EditorConfigFiles Include=\"{EscapeXml(warnOnlyConfigPath)}\" />");
        }

        sb.AppendLine("    </ItemGroup>");
        sb.AppendLine("  </Target>");
    }

    private static (bool Success, string Output) ExecuteDotnetBuild(CheckOptions options, string targetsPath)
    {
        string workingDir = Directory.Exists(options.TargetPath)
            ? options.TargetPath
            : (Path.GetDirectoryName(Path.GetFullPath(options.TargetPath)) ?? Directory.GetCurrentDirectory());

        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (string argument in BuildDotnetArguments(options, targetsPath))
        {
            psi.ArgumentList.Add(argument);
        }

        using Process? process = Process.Start(psi);
        if (process is null)
        {
            return (false, "Failed to start 'dotnet build'.");
        }

        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        string combined = string.IsNullOrWhiteSpace(stderr)
            ? stdout.TrimEnd()
            : $"{stdout.TrimEnd()}\n{stderr.TrimEnd()}";

        return (process.ExitCode == 0, combined);
    }

    private static string EscapeXml(string value)
        => SecurityElement.Escape(value) ?? value;
}
