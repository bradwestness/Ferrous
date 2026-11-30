using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Ferrous.Results;

namespace Ferrous.Tool.Commands;

internal static class TestCommand
{
    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    [RequiresUnreferencedCode("Executes compiled doc-test assemblies via reflection.")]
    public static Result<string, string> Run(string[] args)
    {
        string path = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal)
            ? args[0]
            : Directory.GetCurrentDirectory();

        bool skipDotnetTest = args.Contains("--no-dotnet-test", StringComparer.OrdinalIgnoreCase);
        bool skipDocTest = args.Contains("--no-doctest", StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        bool allPassed = true;

        if (!skipDotnetTest)
        {
            (bool ok, string output) = RunDotnetTest(path);
            sb.AppendLine(output);
            if (!ok)
            {
                allPassed = false;
            }
        }

        if (!skipDocTest)
        {
            Result<string, string> docResult = DocTestCommand.Run([path]);
            if (docResult.TryGetOk(out string? okMsg))
            {
                sb.AppendLine(okMsg);
            }
            else
            {
                allPassed = false;
                sb.AppendLine(docResult.Match(static _ => string.Empty, static e => e));
            }
        }

        string summary = sb.ToString().TrimEnd();
        return allPassed
            ? Result.Ok<string, string>(summary)
            : Result.Err<string, string>(summary);
    }

    private static (bool Success, string Output) RunDotnetTest(string path)
    {
        var psi = new ProcessStartInfo("dotnet", "test")
        {
            WorkingDirectory = Directory.Exists(path) ? path : (Path.GetDirectoryName(path) ?? Directory.GetCurrentDirectory()),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        using Process? process = Process.Start(psi);
        if (process is null)
        {
            return (false, "Failed to start 'dotnet test'.");
        }

        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        string combined = string.IsNullOrWhiteSpace(stderr)
            ? stdout.TrimEnd()
            : $"{stdout.TrimEnd()}\n{stderr.TrimEnd()}";
        return (process.ExitCode == 0, combined);
    }
}
