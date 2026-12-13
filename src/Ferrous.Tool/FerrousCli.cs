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
    [RequiresAssemblyFiles("expand and doctest inspect loaded assembly locations")]
    [RequiresUnreferencedCode("doctest executes compiled snippets via reflection")]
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
            "check" => CheckCommand.Run(rest),
            "doctest" => DocTestCommand.Run(rest),
            "test" => TestCommand.Run(rest),
            "doc" => DocCommand.Run(rest),
            "migrate" => MigrateCommand.Run(rest),
            "bench" => BenchCommand.Run(rest),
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
                if (error.TrimStart().StartsWith('{'))
                {
                    stdout.WriteLine(error);
                }
                else
                {
                    stderr.WriteLine($"error: {error}");
                }

                return 1;
            });
    }

    private static void PrintUsage(TextWriter stdout)
    {
        stdout.WriteLine("dotnet fe — Rust-inspired CLI tooling for .NET (Ferrous)");
        stdout.WriteLine();
        stdout.WriteLine("Usage:");
        stdout.WriteLine("  dotnet fe expand <path> [--type <Name>]                                     Expand [DiscriminatedUnion] / [Newtype] generated C#");
        stdout.WriteLine("  dotnet fe graph <path> [--format mermaid|text] [--write <file>]             Visualize [Typestate] state machine (or update Markdown)");
        stdout.WriteLine("  dotnet fe init [dir] [--strict] [--props] [--analyzers-only]                Configure .editorconfig (and Directory.Build.props with --strict/--props/--analyzers-only)");
        stdout.WriteLine("  dotnet fe check [path] [--pedantic] [--warn-only] [--embed-attributes]      Run Ferrous Roslyn analyzers on any project/solution without modifying .csproj");
        stdout.WriteLine("                        [--sarif <file>] [--summary] [--baseline <sarif>]     Merge multi-project SARIF 2.1.0, group counts, and fail only on new issues");
        stdout.WriteLine("                        [--rules <prefix|id,...>] [--format text|json]        Filter by FE* rule prefix/ID and emit machine-readable JSON for CI/agents");
        stdout.WriteLine("                        [-c <config>] [--no-restore] [--no-relax-tests]       Configure build mode, restore behavior, and test-project relaxation");
        stdout.WriteLine("  dotnet fe audit [dir] [--packages] [--allow-licenses <SPDX>]                Audit build hygiene, pinned packages, and SPDX licenses");
        stdout.WriteLine("                        [--lockfile] [--semver] [--aot] [--cve]               Check lockfile, SemVer validation, NativeAOT, and CVEs");
        stdout.WriteLine("                        [--suppressions] [--format text|json|sarif]           Detect unjustified FE* suppressions; emit JSON or SARIF 2.1.0");
        stdout.WriteLine("  dotnet fe doctest [path] [--no-md]                                          Compile and run XML <example><code> & Markdown doc-tests");
        stdout.WriteLine("  dotnet fe test [path] [--no-dotnet-test] [--no-doctest]                     Run unit tests and executable doc-tests together");
        stdout.WriteLine("  dotnet fe doc [path] [--output <dir>] [--title <name>] [--logo <file>]      Build searchable static HTML API docs (--watch, --open)");
        stdout.WriteLine("  dotnet fe migrate [path] [--report | --apply]                               Scan for C# -> Ferrous migration opportunities and apply safe upgrades");
        stdout.WriteLine("  dotnet fe bench [path] [--filter <pattern>] [--dry-run]                     Locate and run BenchmarkDotNet suites in Release mode");
    }
}
