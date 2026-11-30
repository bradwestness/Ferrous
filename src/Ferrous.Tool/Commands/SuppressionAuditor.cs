using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ferrous.Tool.Commands;

internal sealed record AuditCheck(string Name, string Status, string Message);

internal sealed record SuppressionFinding(string FilePath, int Line, string Kind, string Snippet);

internal static partial class SuppressionAuditor
{
    [GeneratedRegex(@"^\s*#pragma\s+warning\s+disable\b(?<rest>.*)$", RegexOptions.Compiled)]
    private static partial Regex PragmaDisableRegex();

    [GeneratedRegex(@"\[(?:System\.Diagnostics\.CodeAnalysis\.)?SuppressMessage\s*\((?<args>[^)]*)\)\]", RegexOptions.Compiled)]
    private static partial Regex SuppressMessageRegex();

    [GeneratedRegex(@"\bFE\d{4}\b", RegexOptions.Compiled)]
    private static partial Regex FerrousRuleRegex();

    [GeneratedRegex(@"Justification\s*=\s*""(?<just>[^""]*)""", RegexOptions.Compiled)]
    private static partial Regex JustificationRegex();

    public static List<SuppressionFinding> ScanDirectory(string dir)
    {
        var findings = new List<SuppressionFinding>();
        IEnumerable<string> csFiles = Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
            .Where(static p => !CliHelpers.IsBuildArtifactPath(p));

        foreach (string file in csFiles)
        {
            ScanFile(file, dir, findings);
        }

        return findings;
    }

    private static void ScanFile(string file, string rootDir, List<SuppressionFinding> findings)
    {
        string[] lines = File.ReadAllLines(file);
        string relative = Path.GetRelativePath(rootDir, file).Replace('\\', '/');

        bool inRawString = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Contains("\"\"\"", StringComparison.Ordinal))
            {
                inRawString = !inRawString;
                continue;
            }

            if (inRawString)
            {
                continue;
            }

            Match pragma = PragmaDisableRegex().Match(line);
            if (pragma.Success)
            {
                string rest = pragma.Groups["rest"].Value;
                int commentIdx = rest.IndexOf("//", StringComparison.Ordinal);
                string codePart = commentIdx >= 0 ? rest[..commentIdx].Trim() : rest.Trim();
                string commentPart = commentIdx >= 0 ? rest[(commentIdx + 2)..].Trim() : string.Empty;

                bool isBlanket = codePart.Length == 0;
                bool touchesFerrous = FerrousRuleRegex().IsMatch(codePart);
                if ((isBlanket || touchesFerrous) && commentPart.Length < 4)
                {
                    findings.Add(new SuppressionFinding(
                        relative,
                        i + 1,
                        isBlanket ? "Blanket #pragma warning disable" : "Unjustified #pragma warning disable FE*",
                        line.Trim()));
                }
            }

            Match suppressAttr = SuppressMessageRegex().Match(line);
            if (suppressAttr.Success)
            {
                string args = suppressAttr.Groups["args"].Value;
                if (FerrousRuleRegex().IsMatch(args))
                {
                    Match just = JustificationRegex().Match(args);
                    if (!just.Success || just.Groups["just"].Value.Trim().Length < 4)
                    {
                        findings.Add(new SuppressionFinding(
                            relative,
                            i + 1,
                            "Unjustified [SuppressMessage] for FE*",
                            line.Trim()));
                    }
                }
            }
        }
    }

    public static string FormatJson(int filesScanned, bool passed, List<AuditCheck> checks, List<SuppressionFinding> suppressions)
    {
        var sb = new StringBuilder();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("passed", passed);
            writer.WriteNumber("filesScanned", filesScanned);

            writer.WriteStartArray("checks");
            foreach (AuditCheck check in checks)
            {
                writer.WriteStartObject();
                writer.WriteString("name", check.Name);
                writer.WriteString("status", check.Status);
                writer.WriteString("message", check.Message);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("unjustifiedSuppressions");
            foreach (SuppressionFinding finding in suppressions)
            {
                writer.WriteStartObject();
                writer.WriteString("file", finding.FilePath);
                writer.WriteNumber("line", finding.Line);
                writer.WriteString("kind", finding.Kind);
                writer.WriteString("snippet", finding.Snippet);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        sb.Append(Encoding.UTF8.GetString(stream.ToArray()));
        return sb.ToString();
    }

    public static string FormatSarif(List<AuditCheck> checks, List<SuppressionFinding> suppressions)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("$schema", "https://json.schemastore.org/sarif-2.1.0.json");
            writer.WriteString("version", "2.1.0");
            writer.WriteStartArray("runs");
            writer.WriteStartObject();

            writer.WriteStartObject("tool");
            writer.WriteStartObject("driver");
            writer.WriteString("name", "Ferrous.Audit");
            writer.WriteString("informationUri", "https://ferrous.westness.cc/");
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WriteStartArray("results");
            foreach (AuditCheck check in checks)
            {
                if (check.Status == "PASS")
                {
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteString("ruleId", $"FEAUDIT-{check.Name}");
                writer.WriteString("level", check.Status == "FAIL" ? "error" : "warning");
                writer.WriteStartObject("message");
                writer.WriteString("text", check.Message);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            foreach (SuppressionFinding finding in suppressions)
            {
                writer.WriteStartObject();
                writer.WriteString("ruleId", "FEAUDIT-SUPPRESSION");
                writer.WriteString("level", "error");
                writer.WriteStartObject("message");
                writer.WriteString("text", string.Create(CultureInfo.InvariantCulture, $"{finding.Kind}: {finding.Snippet}"));
                writer.WriteEndObject();
                writer.WriteStartArray("locations");
                writer.WriteStartObject();
                writer.WriteStartObject("physicalLocation");
                writer.WriteStartObject("artifactLocation");
                writer.WriteString("uri", finding.FilePath);
                writer.WriteEndObject();
                writer.WriteStartObject("region");
                writer.WriteNumber("startLine", finding.Line);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
