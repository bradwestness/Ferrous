using System.Diagnostics;
using Ferrous.Results;

namespace Ferrous.Tool.Commands;

/// <summary>
/// Implements <c>dotnet fe bench [path] [--filter &lt;pattern&gt;] [--dry-run]</c> — a lightweight
/// <c>cargo bench</c>-inspired runner that locates BenchmarkDotNet projects and executes them in Release mode.
/// </summary>
public static class BenchCommand
{
    /// <summary>Executes the <c>bench</c> subcommand.</summary>
    public static Result<string, string> Run(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string targetPath = ".";
        string? filter = null;
        bool dryRun = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--dry-run")
            {
                dryRun = true;
            }
            else if (arg is "--filter" && args.Get(i + 1).TryGetValue(out string? filterValue))
            {
                filter = filterValue;
                i++;
            }
            else if (arg.StartsWith('-'))
            {
                return Result.Err<string, string>($"Unknown option '{arg}'. Supported: --filter <pattern>, --dry-run.");
            }
            else
            {
                targetPath = arg;
            }
        }

        Result<string, string> projectResult = ResolveBenchmarkProject(targetPath);
        if (!projectResult.TryGetOk(out string? projectPath))
        {
            return projectResult;
        }

        string dotnetArgs = BuildDotnetArgs(projectPath, filter);
        if (dryRun)
        {
            return Result.Ok<string, string>($"dotnet {dotnetArgs}");
        }

        return ExecuteDotnetBench(dotnetArgs);
    }

    internal static Result<string, string> ResolveBenchmarkProject(string path)
    {
        if (File.Exists(path) && path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Ok<string, string>(Path.GetFullPath(path));
        }

        if (!Directory.Exists(path))
        {
            return Result.Err<string, string>($"Path '{path}' does not exist.");
        }

        foreach (string csproj in Directory.EnumerateFiles(path, "*.csproj", SearchOption.AllDirectories))
        {
            if (CliHelpers.IsBuildArtifactPath(csproj))
            {
                continue;
            }

            string text = File.ReadAllText(csproj);
            if (text.Contains("BenchmarkDotNet", StringComparison.OrdinalIgnoreCase))
            {
                return Result.Ok<string, string>(Path.GetFullPath(csproj));
            }
        }

        return Result.Err<string, string>($"No BenchmarkDotNet project found under '{path}'.");
    }

    private static string BuildDotnetArgs(string projectPath, string? filter)
    {
        string baseArgs = $"run --project \"{projectPath}\" -c Release --";
        return string.IsNullOrWhiteSpace(filter)
            ? $"{baseArgs} --filter *"
            : $"{baseArgs} --filter \"{filter}\"";
    }

    private static Result<string, string> ExecuteDotnetBench(string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        using Process? process = Process.Start(psi);
        if (process is null)
        {
            return Result.Err<string, string>("Failed to launch 'dotnet' process.");
        }

        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return process.ExitCode == 0
            ? Result.Ok<string, string>(stdout.TrimEnd())
            : Result.Err<string, string>($"Benchmark run exited with code {process.ExitCode}: {stderr.Trim()}");
    }
}
