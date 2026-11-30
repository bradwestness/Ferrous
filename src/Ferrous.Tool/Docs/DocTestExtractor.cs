using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Ferrous.Tool.Docs;

internal enum DocTestMode
{
    Run,
    NoRun,
    CompileFail,
    Ignore,
}

internal sealed class DocTestSnippet
{
    public DocTestSnippet(
        string filePath,
        int startLine,
        string code,
        DocTestMode mode,
        string[] expectedDiagnosticIds)
    {
        FilePath = filePath;
        StartLine = startLine;
        Code = code;
        Mode = mode;
        ExpectedDiagnosticIds = expectedDiagnosticIds;
    }

    public string FilePath { get; }

    public int StartLine { get; }

    public string Code { get; }

    public DocTestMode Mode { get; }

    public string[] ExpectedDiagnosticIds { get; }
}

internal static partial class DocTestExtractor
{
    [GeneratedRegex(@"compile_fail\(([^)]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex CompileFailIdsRegex();

    public static List<DocTestSnippet> ExtractFromPath(string rootPath, bool includeMarkdown)
    {
        var snippets = new List<DocTestSnippet>();
        if (File.Exists(rootPath))
        {
            ExtractFromFile(rootPath, snippets);
            return snippets;
        }

        if (!Directory.Exists(rootPath))
        {
            return snippets;
        }

        foreach (string file in Directory.EnumerateFiles(rootPath, "*.cs", SearchOption.AllDirectories))
        {
            if (IsBuildArtifact(file))
            {
                continue;
            }

            ExtractFromCSharpFile(file, snippets);
        }

        if (includeMarkdown)
        {
            foreach (string file in Directory.EnumerateFiles(rootPath, "*.md", SearchOption.AllDirectories))
            {
                if (IsBuildArtifact(file))
                {
                    continue;
                }

                ExtractFromMarkdownFile(file, snippets);
            }
        }

        return snippets;
    }

    private static void ExtractFromFile(string file, List<DocTestSnippet> snippets)
    {
        string ext = Path.GetExtension(file);
        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            ExtractFromCSharpFile(file, snippets);
        }
        else if (ext.Equals(".md", StringComparison.OrdinalIgnoreCase))
        {
            ExtractFromMarkdownFile(file, snippets);
        }
    }

    private static void ExtractFromCSharpFile(string filePath, List<DocTestSnippet> snippets)
    {
        string[] lines = File.ReadAllLines(filePath);
        bool inExample = false;
        bool inCode = false;
        int startLine = 0;
        var buffer = new StringBuilder();

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].TrimStart();
            if (!trimmed.StartsWith("///", StringComparison.Ordinal))
            {
                inExample = false;
                inCode = false;
                buffer.Clear();
                continue;
            }

            string content = trimmed.Length > 3 && trimmed[3] == ' ' ? trimmed[4..] : trimmed[3..];

            if (!inExample && content.Contains("<example>", StringComparison.OrdinalIgnoreCase))
            {
                inExample = true;
            }

            if (inExample && !inCode && content.Contains("<code>", StringComparison.OrdinalIgnoreCase))
            {
                inCode = true;
                startLine = i + 1;
                buffer.Clear();
                int afterOpen = content.IndexOf("<code>", StringComparison.OrdinalIgnoreCase) + 6;
                string rest = content[afterOpen..];
                if (!string.IsNullOrWhiteSpace(rest))
                {
                    if (TryCloseCodeTag(rest, filePath, startLine, buffer, snippets))
                    {
                        inCode = false;
                    }
                    else
                    {
                        buffer.AppendLine(rest);
                    }
                }

                continue;
            }

            if (inCode)
            {
                if (TryCloseCodeTag(content, filePath, startLine, buffer, snippets))
                {
                    inCode = false;
                }
                else
                {
                    buffer.AppendLine(content);
                }
            }

            if (inExample && content.Contains("</example>", StringComparison.OrdinalIgnoreCase))
            {
                inExample = false;
            }
        }
    }

    private static bool TryCloseCodeTag(
        string content,
        string filePath,
        int startLine,
        StringBuilder buffer,
        List<DocTestSnippet> snippets)
    {
        int closeIdx = content.IndexOf("</code>", StringComparison.OrdinalIgnoreCase);
        if (closeIdx < 0)
        {
            return false;
        }

        string beforeClose = content[..closeIdx];
        if (!string.IsNullOrWhiteSpace(beforeClose))
        {
            buffer.AppendLine(beforeClose);
        }

        string decoded = WebUtility.HtmlDecode(buffer.ToString()).Trim();
        if (decoded.Length > 0)
        {
            (DocTestMode mode, string[] ids) = ParseDirectives(string.Empty, decoded);
            snippets.Add(new DocTestSnippet(filePath, startLine, decoded, mode, ids));
        }

        buffer.Clear();
        return true;
    }

    private static void ExtractFromMarkdownFile(string filePath, List<DocTestSnippet> snippets)
    {
        string[] lines = File.ReadAllLines(filePath);
        bool inFence = false;
        string fenceInfo = string.Empty;
        int startLine = 0;
        var buffer = new StringBuilder();

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].TrimStart();
            if (!inFence)
            {
                if (trimmed.StartsWith("```csharp", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("```cs ", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("```cs", StringComparison.OrdinalIgnoreCase))
                {
                    inFence = true;
                    fenceInfo = trimmed;
                    startLine = i + 1;
                    buffer.Clear();
                }

                continue;
            }

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                string code = buffer.ToString().Trim();
                if (code.Length > 0)
                {
                    (DocTestMode mode, string[] ids) = ParseDirectives(fenceInfo, code);
                    snippets.Add(new DocTestSnippet(filePath, startLine, code, mode, ids));
                }

                inFence = false;
                buffer.Clear();
                continue;
            }

            buffer.AppendLine(lines[i]);
        }
    }

    private static (DocTestMode Mode, string[] ExpectedIds) ParseDirectives(string fenceInfo, string code)
    {
        string firstLine = code.Split('\n', 2)[0].Trim();
        string header = $"{fenceInfo} {firstLine}";

        if (header.Contains("ignore", StringComparison.OrdinalIgnoreCase))
        {
            return (DocTestMode.Ignore, []);
        }

        Match failWithIds = CompileFailIdsRegex().Match(header);
        if (failWithIds.Success)
        {
            string[] ids = [.. failWithIds.Groups[1].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            return (DocTestMode.CompileFail, ids);
        }

        if (header.Contains("compile_fail", StringComparison.OrdinalIgnoreCase))
        {
            return (DocTestMode.CompileFail, []);
        }

        if (header.Contains("no_run", StringComparison.OrdinalIgnoreCase))
        {
            return (DocTestMode.NoRun, []);
        }

        return (DocTestMode.Run, []);
    }

    private static bool IsBuildArtifact(string path)
    {
        return path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || path.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
    }
}
