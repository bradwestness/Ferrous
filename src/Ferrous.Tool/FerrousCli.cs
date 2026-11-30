using System.Diagnostics.CodeAnalysis;
using Ferrous.Results;
using Ferrous.Tool.Commands;

namespace Ferrous.Tool;

/// <summary>
/// Entrypoint and command dispatcher for the <c>dotnet fe</c> CLI tool.
/// </summary>
public static class FerrousCli
{
    /// <summary>
    /// Executes the <c>dotnet fe</c> CLI with the provided arguments and writers.
    /// </summary>
    [RequiresAssemblyFiles("expand command inspects loaded assembly locations")]
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(stdout);
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        Result<string, string> result = command switch
        {
            "expand" => ExpandCommand.Run(rest),
            "graph" => GraphCommand.Run(rest),
            "init" => InitCommand.Run(rest),
            "audit" => AuditCommand.Run(rest),
            _ => Result.Err<string, string>($"Unknown command '{args[0]}'. Run 'dotnet fe --help' for usage."),
        };

        return result.Match(
            onOk: output =>
            {
                if (!string.IsNullOrEmpty(output))
                {
                    stdout.WriteLine(output);
                }

                return 0;
            },
            onErr: error =>
            {
                stderr.WriteLine($"error: {error}");
                return 1;
            });
    }

    private static void PrintUsage(TextWriter stdout)
    {
        stdout.WriteLine("dotnet fe — Rust-inspired CLI tooling for .NET (Ferrous)");
        stdout.WriteLine();
        stdout.WriteLine("Usage:");
        stdout.WriteLine("  dotnet fe expand <path> [--type <Name>]                       Expand [DiscriminatedUnion] / [Newtype] generated C#");
        stdout.WriteLine("  dotnet fe graph <path> [--format mermaid|text] [--write <f>]  Visualize [Typestate] state machine (or update Markdown)");
        stdout.WriteLine("  dotnet fe init [dir] [--strict]                               Configure .editorconfig for FE* diagnostics");
        stdout.WriteLine("  dotnet fe audit [dir] [--packages] [--allow-licenses <SPDX>]  Audit build hygiene, pinned packages, and SPDX licenses");
    }
}
