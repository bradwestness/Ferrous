using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Ferrous.Results;

namespace Ferrous.Tool.Commands;

internal static class CheckCommand
{
    public static Result<string, string> Run(string[] args)
    {
        bool requestedJson = CheckArgsParser.RequestsJsonOutput(args);
        Result<CheckOptions, string> parsedOptions = ParseArgs(args);
        if (!parsedOptions.TryGetOk(out CheckOptions? options))
        {
            string parseError = parsedOptions.TryGetErr(out string? err) ? err : "Failed to parse arguments.";
            return FormatErrorResult(null, requestedJson, parseError);
        }

        if (options.ShowHelp)
        {
            return Result.Ok<string, string>(CheckArgsParser.BuildUsageText());
        }

        bool emitJson = options.Format == CheckOutputFormat.Json;
        if (!File.Exists(options.TargetPath) && !Directory.Exists(options.TargetPath))
        {
            return FormatErrorResult(options, emitJson, $"Path '{options.TargetPath}' does not exist.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaselinePath) &&
            !string.IsNullOrWhiteSpace(options.SarifPath) &&
            AreSameFilePath(options.BaselinePath, options.SarifPath))
        {
            return FormatErrorResult(
                options,
                emitJson,
                "Options '--baseline' and '--sarif' cannot point to the same file; run without '--baseline' to regenerate a baseline.");
        }

        string analyzersDir = Path.Combine(AppContext.BaseDirectory, "analyzers");
        if (!Directory.Exists(analyzersDir))
        {
            return FormatErrorResult(
                options,
                emitJson,
                $"Bundled Ferrous analyzers were not found at '{analyzersDir}'. Reinstall or rebuild Ferrous.Tool.");
        }

        string baseDir = ResolveBaseDirectory(options.TargetPath);
        List<CheckDiagnostic>? baselineDiagnostics = null;
        if (!string.IsNullOrWhiteSpace(options.BaselinePath))
        {
            Result<List<CheckDiagnostic>, string> baselineResult =
                CheckSarifAnalyzer.LoadBaselineSarif(options.BaselinePath, baseDir, options.Rules);
            if (!baselineResult.TryGetOk(out baselineDiagnostics))
            {
                string baselineError = baselineResult.TryGetErr(out string? err) ? err : "Failed to load baseline SARIF.";
                return FormatErrorResult(options, emitJson, baselineError);
            }
        }

        return ExecuteCheck(options, analyzersDir, baseDir, baselineDiagnostics);
    }

    internal static Result<CheckOptions, string> ParseArgs(string[] args)
        => CheckArgsParser.Parse(args);

    internal static List<string> BuildDotnetArguments(CheckOptions options, string targetsPath)
    {
        List<string> args = ["build"];

        if (File.Exists(options.TargetPath))
        {
            args.Add(Path.GetFullPath(options.TargetPath));
        }

        args.Add("--no-incremental");
        args.Add("--disable-build-servers");
        args.Add($"-p:CustomAfterMicrosoftCommonTargets={targetsPath}");

        if (!options.RelaxTests)
        {
            args.Add("-p:FerrousRelaxInTests=false");
        }

        if (options.WarnOnly || !string.IsNullOrWhiteSpace(options.BaselinePath))
        {
            args.Add("-p:TreatWarningsAsErrors=false");
            args.Add("-p:MSBuildTreatWarningsAsErrors=false");
            args.Add("-p:CodeAnalysisTreatWarningsAsErrors=false");
            args.Add("-p:WarningsAsErrors=");
        }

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

    private static Result<string, string> ExecuteCheck(
        CheckOptions options,
        string analyzersDir,
        string baseDir,
        List<CheckDiagnostic>? baselineDiagnostics)
    {
        bool captureSarif = ShouldCaptureSarif(options);
        string targetsPath = Path.Combine(
            Path.GetTempPath(),
            $"ferrous-check-{Guid.NewGuid():N}.targets");

        string? sarifTempDir = captureSarif
            ? Path.Combine(Path.GetTempPath(), $"ferrous-sarif-{Guid.NewGuid():N}")
            : null;

        string? overrideGlobalConfigPath = null;

        try
        {
            if (sarifTempDir is not null)
            {
                Directory.CreateDirectory(sarifTempDir);
            }

            string? overrideConfig = CheckTargetsBuilder.BuildOverrideGlobalConfigContent(analyzersDir, options);
            if (overrideConfig is not null)
            {
                overrideGlobalConfigPath = Path.Combine(
                    Path.GetTempPath(),
                    $"ferrous-rules-{Guid.NewGuid():N}.globalconfig");
                File.WriteAllText(overrideGlobalConfigPath, overrideConfig);
            }

            string targetsXml = CheckTargetsBuilder.BuildInjectionTargetsContent(
                analyzersDir,
                options,
                sarifTempDir,
                overrideGlobalConfigPath);
            File.WriteAllText(targetsPath, targetsXml);

            (bool buildSuccess, string buildOutput) = ExecuteDotnetBuild(options, targetsPath, baseDir);

            if (sarifTempDir is null)
            {
                return buildSuccess
                    ? Result.Ok<string, string>(buildOutput)
                    : Result.Err<string, string>(buildOutput);
            }

            return BuildFinalResult(
                options,
                buildSuccess,
                buildOutput,
                sarifTempDir,
                baseDir,
                baselineDiagnostics);
        }
        finally
        {
            _ = TryDeleteFile(targetsPath);
            _ = TryDeleteFile(overrideGlobalConfigPath);
            _ = TryDeleteDirectory(sarifTempDir);
        }
    }

    private static Result<string, string> BuildFinalResult(
        CheckOptions options,
        bool buildSuccess,
        string buildOutput,
        string sarifTempDir,
        string baseDir,
        List<CheckDiagnostic>? baselineDiagnostics)
    {
        bool emitJson = options.Format == CheckOutputFormat.Json;
        bool writeSarif = !string.IsNullOrWhiteSpace(options.SarifPath);
        Result<SarifAnalysisResult, string> analysisResult = CheckSarifAnalyzer.LoadSarifDirectory(
            sarifTempDir,
            baseDir,
            options.Rules,
            collectMergedRuns: writeSarif);

        if (!analysisResult.TryGetOk(out SarifAnalysisResult? analysis))
        {
            string sarifError = analysisResult.TryGetErr(out string? err) ? err : "Unknown SARIF error.";
            return FormatErrorResult(options, emitJson, $"Failed to process SARIF output: {sarifError}");
        }

        BaselineComparison? baselineComparison = baselineDiagnostics is not null && !string.IsNullOrWhiteSpace(options.BaselinePath)
            ? CheckBaselineMatcher.Compare(options.BaselinePath, baselineDiagnostics, analysis.Diagnostics, analysis.RawRunCount)
            : null;

        bool fatalBuildFailure = baselineComparison is not null
            ? !buildSuccess
            : !buildSuccess && (analysis.RawRunCount == 0 || analysis.HasNonFerrousBuildErrors || analysis.Summary.Errors == 0);

        if (writeSarif && analysis.MergedRuns is not null && (!fatalBuildFailure || analysis.RawRunCount > 0))
        {
            string mergedSarifPath = Path.GetFullPath(options.SarifPath ?? string.Empty);
            Result<bool, string> writeResult = CheckSarifAnalyzer.WriteMergedSarif(mergedSarifPath, analysis.MergedRuns);
            if (writeResult.TryGetErr(out string? writeError))
            {
                return FormatErrorResult(options, emitJson, writeError);
            }
        }

        bool passed = !fatalBuildFailure && (baselineComparison is not null
            ? options.WarnOnly || baselineComparison.NewDiagnostics.Count == 0
            : buildSuccess);

        string output = emitJson
            ? CheckReportFormatter.FormatJsonReport(options, passed, buildSuccess, buildOutput, analysis, baselineComparison)
            : (options.Summary || baselineComparison is not null)
                ? CheckReportFormatter.FormatTextReport(options, buildSuccess, fatalBuildFailure, buildOutput, analysis, baselineComparison)
                : buildOutput;

        return passed
            ? Result.Ok<string, string>(output)
            : Result.Err<string, string>(output);
    }

    private static Result<string, string> FormatErrorResult(CheckOptions? options, bool emitJson, string message)
        => emitJson
            ? Result.Err<string, string>(CheckReportFormatter.FormatJsonError(options, message))
            : Result.Err<string, string>(message);

    private static bool AreSameFilePath(string pathA, string pathB)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return Path.GetFullPath(pathA).Equals(Path.GetFullPath(pathB), comparison);
    }

    private static bool ShouldCaptureSarif(CheckOptions options)
        => !string.IsNullOrWhiteSpace(options.SarifPath) ||
           options.Summary ||
           !string.IsNullOrWhiteSpace(options.BaselinePath) ||
           options.Format == CheckOutputFormat.Json;

    private static string ResolveBaseDirectory(string targetPath)
        => Directory.Exists(targetPath)
            ? Path.GetFullPath(targetPath)
            : (Path.GetDirectoryName(Path.GetFullPath(targetPath)) ?? Directory.GetCurrentDirectory());

    private static (bool Success, string Output) ExecuteDotnetBuild(
        CheckOptions options,
        string targetsPath,
        string workingDir)
    {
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

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Win32Exception ex)
        {
            return (false, $"Failed to start 'dotnet build': {ex.Message}");
        }

        if (process is null)
        {
            return (false, "Failed to start 'dotnet build'.");
        }

        using (process)
        {
            var stderrBuilder = new StringBuilder();
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    stderrBuilder.AppendLine(e.Data);
                }
            };

            process.BeginErrorReadLine();
            string stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();

            string stderr = stderrBuilder.ToString();
            string combined = string.IsNullOrWhiteSpace(stderr)
                ? stdout.TrimEnd()
                : $"{stdout.TrimEnd()}\n{stderr.TrimEnd()}";

            return (process.ExitCode == 0, combined);
        }
    }

    private static bool TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return true;
        }

        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            return true;
        }

        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
