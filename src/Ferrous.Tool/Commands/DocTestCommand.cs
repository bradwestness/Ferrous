using System.Diagnostics.CodeAnalysis;
using System.Text;
using Ferrous.Results;
using Ferrous.Tool.Docs;

namespace Ferrous.Tool.Commands;

internal static class DocTestCommand
{
    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    [RequiresUnreferencedCode("Executes compiled doc-test assemblies via reflection.")]
    public static Result<string, string> Run(string[] args)
    {
        string path = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal)
            ? args[0]
            : Directory.GetCurrentDirectory();

        bool includeMarkdown = !args.Contains("--no-md", StringComparer.OrdinalIgnoreCase);

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return Result.Err<string, string>($"Path not found: {path}");
        }

        List<DocTestSnippet> snippets = DocTestExtractor.ExtractFromPath(path, includeMarkdown);
        if (snippets.Count == 0)
        {
            return Result.Ok<string, string>($"Ferrous DocTest: 0 doc-tests found under '{path}'.");
        }

        int passed = 0;
        int failed = 0;
        int skipped = 0;
        var sb = new StringBuilder();
        sb.Append("Ferrous DocTest (").Append(snippets.Count).AppendLine(" snippet(s) discovered):");

        foreach (DocTestSnippet snippet in snippets)
        {
            DocTestOutcome outcome = DocTestRunner.Execute(snippet);
            string relPath = File.Exists(path)
                ? Path.GetFileName(snippet.FilePath)
                : Path.GetRelativePath(path, snippet.FilePath);

            if (outcome.Skipped)
            {
                skipped++;
                sb.Append("  [SKIP] ").Append(relPath).Append(':').Append(snippet.StartLine).AppendLine();
            }
            else if (outcome.Passed)
            {
                passed++;
                sb.Append("  [PASS] ").Append(relPath).Append(':').Append(snippet.StartLine)
                    .Append(" (").Append(snippet.Mode).AppendLine(")");
            }
            else
            {
                failed++;
                sb.Append("  [FAIL] ").Append(relPath).Append(':').Append(snippet.StartLine)
                    .Append(" (").Append(snippet.Mode).AppendLine(")");
                if (!string.IsNullOrWhiteSpace(outcome.Error))
                {
                    sb.Append("         ").AppendLine(outcome.Error.Replace("\n", "\n         ", StringComparison.Ordinal));
                }
            }
        }

        sb.Append("Summary: ").Append(passed).Append(" passed, ").Append(failed).Append(" failed, ").Append(skipped).Append(" skipped.");
        string report = sb.ToString();
        return failed == 0
            ? Result.Ok<string, string>(report)
            : Result.Err<string, string>(report);
    }
}
