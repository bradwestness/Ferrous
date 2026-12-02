using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using Ferrous.Results;

namespace Ferrous.Tool.Commands;

internal sealed record CheckOptions(
    string TargetPath,
    bool Pedantic,
    bool EmbedAttributes,
    bool NoRestore,
    bool RelaxTests,
    string? Configuration,
    string? SarifPath);

internal static class CheckCommand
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

        try
        {
            string targetsXml = BuildInjectionTargetsContent(analyzersDir, options);
            File.WriteAllText(targetsPath, targetsXml);

            (bool success, string output) = ExecuteDotnetBuild(options, targetsPath);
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
        }
    }

    internal static CheckOptions ParseArgs(string[] args)
    {
        string? targetPath = null;
        bool pedantic = false;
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
            EmbedAttributes: embedAttributes,
            NoRestore: noRestore,
            RelaxTests: relaxTests,
            Configuration: configuration,
            SarifPath: sarifPath);
    }

    internal static string BuildInjectionTargetsContent(string analyzersDir, CheckOptions options)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<Project>");

        if (options.Pedantic || options.EmbedAttributes)
        {
            sb.AppendLine("  <PropertyGroup>");
            if (options.Pedantic)
            {
                sb.AppendLine("    <FerrousPedantic>true</FerrousPedantic>");
            }

            if (options.EmbedAttributes)
            {
                sb.AppendLine("    <FerrousEmbedAttributes>true</FerrousEmbedAttributes>");
            }

            sb.AppendLine("  </PropertyGroup>");
        }

        if (options.EmbedAttributes)
        {
            sb.AppendLine("  <ItemGroup>");
            sb.AppendLine("    <CompilerVisibleProperty Include=\"FerrousEmbedAttributes\" />");
            sb.AppendLine("  </ItemGroup>");
        }

        AppendAnalyzerInjectionTarget(sb, analyzersDir, options);

        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    internal static List<string> BuildDotnetArguments(CheckOptions options, string targetsPath)
    {
        List<string> args = ["build"];

        if (File.Exists(options.TargetPath))
        {
            args.Add(options.TargetPath);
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

        if (!string.IsNullOrWhiteSpace(options.SarifPath))
        {
            string fullSarifPath = Path.GetFullPath(options.SarifPath);
            args.Add($"-p:ErrorLog={fullSarifPath},version=2.1");
        }

        return args;
    }

    private static void AppendAnalyzerInjectionTarget(StringBuilder sb, string analyzersDir, CheckOptions options)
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
        if (options.Pedantic && File.Exists(pedanticConfig))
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
