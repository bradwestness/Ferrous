using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Ferrous.Tool.Commands;

internal static class CheckReportFormatter
{
    public static CheckSummary BuildSummary(IReadOnlyList<CheckDiagnostic> diagnostics, int runCount)
    {
        int errors = 0;
        int warnings = 0;
        int notes = 0;

        var ruleCounts = new Dictionary<string, (int Count, int Errors, int Warnings, int Notes)>(StringComparer.OrdinalIgnoreCase);
        var projectCounts = new Dictionary<ProjectKey, (string Project, string Tfm, int Count, int Errors, int Warnings, int Notes)>();

        foreach (CheckDiagnostic diag in diagnostics)
        {
            int isErr = diag.Level.Equals("error", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            int isWarn = diag.Level.Equals("warning", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            int isNote = isErr == 0 && isWarn == 0 ? 1 : 0;

            errors += isErr;
            warnings += isWarn;
            notes += isNote;

            ruleCounts.TryGetValue(diag.RuleId, out var r);
            ruleCounts[diag.RuleId] = (r.Count + 1, r.Errors + isErr, r.Warnings + isWarn, r.Notes + isNote);

            var projKey = new ProjectKey(diag.Project.ToUpperInvariant(), diag.TargetFramework.ToUpperInvariant());
            if (projectCounts.TryGetValue(projKey, out var p))
            {
                projectCounts[projKey] = (p.Project, p.Tfm, p.Count + 1, p.Errors + isErr, p.Warnings + isWarn, p.Notes + isNote);
            }
            else
            {
                projectCounts[projKey] = (diag.Project, diag.TargetFramework, 1, isErr, isWarn, isNote);
            }
        }

        List<RuleCountSummary> byRule = [.. ruleCounts
            .Select(static kvp => new RuleCountSummary(kvp.Key, kvp.Value.Count, kvp.Value.Errors, kvp.Value.Warnings, kvp.Value.Notes))
            .OrderByDescending(static r => r.Count)
            .ThenBy(static r => r.RuleId, StringComparer.OrdinalIgnoreCase)];

        List<ProjectCountSummary> byProject = [.. projectCounts.Values
            .Select(static p => new ProjectCountSummary(p.Project, p.Tfm, p.Count, p.Errors, p.Warnings, p.Notes))
            .OrderByDescending(static p => p.Count)
            .ThenBy(static p => p.Project, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static p => p.TargetFramework, StringComparer.OrdinalIgnoreCase)];

        return new CheckSummary(
            Total: diagnostics.Count,
            Errors: errors,
            Warnings: warnings,
            Notes: notes,
            RunCount: runCount,
            ByRule: byRule,
            ByProject: byProject);
    }

    public static string FormatTextReport(
        CheckOptions options,
        bool buildSucceeded,
        bool fatalBuildFailure,
        string rawBuildOutput,
        SarifAnalysisResult analysis,
        BaselineComparison? baseline)
    {
        var sb = new StringBuilder();

        if (fatalBuildFailure)
        {
            if (!string.IsNullOrWhiteSpace(rawBuildOutput))
            {
                sb.AppendLine(rawBuildOutput.TrimEnd());
            }

            if (analysis.RawRunCount > 0 && options.Summary)
            {
                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }

                AppendSummarySection(sb, "Ferrous Check Summary", options, analysis.Summary);
            }

            return sb.Length > 0 ? sb.ToString().TrimEnd() : "Build failed with no output.";
        }

        if (baseline is not null)
        {
            AppendBaselineSection(sb, options, analysis, baseline);
            return sb.ToString().TrimEnd();
        }

        if (!buildSucceeded && analysis.Summary.Errors > 0)
        {
            sb.AppendLine("Errors:");
            foreach (CheckDiagnostic diag in analysis.Diagnostics)
            {
                if (diag.Level.Equals("error", StringComparison.OrdinalIgnoreCase))
                {
                    AppendDiagnosticLine(sb, diag);
                }
            }

            sb.AppendLine();
        }

        AppendSummarySection(sb, "Ferrous Check Summary", options, analysis.Summary);
        return sb.ToString().TrimEnd();
    }

    public static string FormatJsonError(CheckOptions? options, string errorMessage)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("passed", false);
            writer.WriteBoolean("buildSucceeded", false);
            writer.WriteBoolean("pedantic", options?.Pedantic ?? false);
            writer.WriteBoolean("warnOnly", options?.WarnOnly ?? false);

            writer.WriteStartArray("rulesFilter");
            if (options is not null)
            {
                foreach (string rule in options.Rules)
                {
                    writer.WriteStringValue(rule);
                }
            }

            writer.WriteEndArray();
            writer.WriteString("error", errorMessage);
            writer.WritePropertyName("summary");
            WriteSummaryJson(writer, BuildSummary([], runCount: 0));
            writer.WriteStartArray("diagnostics");
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static string FormatJsonReport(
        CheckOptions options,
        bool passed,
        bool buildSucceeded,
        string rawBuildOutput,
        SarifAnalysisResult analysis,
        BaselineComparison? baseline)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("passed", passed);
            writer.WriteBoolean("buildSucceeded", buildSucceeded);
            writer.WriteBoolean("pedantic", options.Pedantic);
            writer.WriteBoolean("warnOnly", options.WarnOnly);

            writer.WriteStartArray("rulesFilter");
            foreach (string rule in options.Rules)
            {
                writer.WriteStringValue(rule);
            }

            writer.WriteEndArray();

            writer.WritePropertyName("summary");
            WriteSummaryJson(writer, analysis.Summary);

            if (baseline is not null)
            {
                writer.WritePropertyName("baseline");
                writer.WriteStartObject();
                writer.WriteString("path", baseline.BaselinePath);
                writer.WriteNumber("baselineTotal", baseline.BaselineTotal);
                writer.WriteNumber("newCount", baseline.NewDiagnostics.Count);
                writer.WriteNumber("baselinedCount", baseline.BaselinedCount);
                writer.WriteNumber("resolvedCount", baseline.ResolvedCount);
                WriteRuleCountsJson(writer, "byRule", baseline.NewSummary.ByRule);
                WriteProjectCountsJson(writer, "byProject", baseline.NewSummary.ByProject);
                writer.WriteEndObject();
            }

            IReadOnlyList<CheckDiagnostic> reportedDiagnostics = baseline is not null
                ? baseline.NewDiagnostics
                : analysis.Diagnostics;

            writer.WriteStartArray("diagnostics");
            foreach (CheckDiagnostic diag in reportedDiagnostics)
            {
                writer.WriteStartObject();
                writer.WriteString("ruleId", diag.RuleId);
                writer.WriteString("level", diag.Level);
                writer.WriteString("project", diag.Project);
                writer.WriteString("targetFramework", diag.TargetFramework);
                writer.WriteString("file", diag.FilePath);
                writer.WriteNumber("line", diag.Line);
                writer.WriteNumber("column", diag.Column);
                writer.WriteString("message", diag.Message);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            if (!buildSucceeded && !string.IsNullOrWhiteSpace(rawBuildOutput))
            {
                writer.WriteString("buildOutput", rawBuildOutput.TrimEnd());
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void AppendBaselineSection(
        StringBuilder sb,
        CheckOptions options,
        SarifAnalysisResult analysis,
        BaselineComparison baseline)
    {
        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"Ferrous Baseline Check ({baseline.NewDiagnostics.Count} new, {baseline.BaselinedCount} baselined, {baseline.ResolvedCount} resolved; baseline: {baseline.BaselinePath})");

        AppendRulesFilterLine(sb, options);

        if (baseline.NewDiagnostics.Count == 0)
        {
            sb.AppendLine("No new diagnostics introduced compared to baseline.");
        }
        else
        {
            sb.AppendLine("New diagnostics:");
            foreach (CheckDiagnostic diag in baseline.NewDiagnostics)
            {
                AppendDiagnosticLine(sb, diag);
            }
        }

        if (options.Summary)
        {
            if (baseline.NewDiagnostics.Count > 0)
            {
                sb.AppendLine();
                AppendSummaryTables(sb, "New Diagnostics By Rule", "New Diagnostics By Project", baseline.NewSummary);
            }

            if (analysis.Summary.Total > 0)
            {
                sb.AppendLine();
                AppendSummaryTables(sb, "All Diagnostics By Rule", "All Diagnostics By Project", analysis.Summary);
            }
        }
    }

    private static void AppendDiagnosticLine(StringBuilder sb, CheckDiagnostic diag)
    {
        string loc = FormatDiagnosticLocation(diag);
        string projTag = string.IsNullOrEmpty(diag.TargetFramework)
            ? diag.Project
            : $"{diag.Project} ({diag.TargetFramework})";
        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"  {loc}: {diag.Level} {diag.RuleId}: {diag.Message} [{projTag}]");
    }

    private static void AppendSummarySection(
        StringBuilder sb,
        string title,
        CheckOptions options,
        CheckSummary summary)
    {
        string notesPart = summary.Notes > 0
            ? string.Create(CultureInfo.InvariantCulture, $", {summary.Notes} note(s)")
            : string.Empty;

        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"{title} ({summary.Total} diagnostic(s): {summary.Errors} error(s), {summary.Warnings} warning(s){notesPart} across {summary.RunCount} project run(s))");

        AppendRulesFilterLine(sb, options);

        if (summary.Total == 0)
        {
            sb.AppendLine("No matching diagnostics found.");
            return;
        }

        AppendSummaryTables(sb, "By Rule", "By Project", summary);
    }

    private static void AppendRulesFilterLine(StringBuilder sb, CheckOptions options)
    {
        if (options.Rules.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Rules filter: {string.Join(", ", options.Rules)}");
        }
    }

    private static void AppendSummaryTables(
        StringBuilder sb,
        string ruleHeading,
        string projectHeading,
        CheckSummary summary)
    {
        if (summary.ByRule.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{ruleHeading}:");
            int maxRuleWidth = summary.ByRule.Max(static r => r.RuleId.Length);
            foreach (RuleCountSummary rule in summary.ByRule)
            {
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"  {rule.RuleId.PadRight(maxRuleWidth)}  {rule.Count,5}  ({FormatSeverityBreakdown(rule.Errors, rule.Warnings, rule.Notes)})");
            }
        }

        if (summary.ByProject.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{projectHeading}:");
            int maxProjectWidth = summary.ByProject.Max(static p => FormatProjectLabel(p).Length);
            foreach (ProjectCountSummary proj in summary.ByProject)
            {
                string label = FormatProjectLabel(proj);
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"  {label.PadRight(maxProjectWidth)}  {proj.Count,5}  ({FormatSeverityBreakdown(proj.Errors, proj.Warnings, proj.Notes)})");
            }
        }
    }

    private static string FormatProjectLabel(ProjectCountSummary proj)
        => string.IsNullOrEmpty(proj.TargetFramework)
            ? proj.Project
            : $"{proj.Project} ({proj.TargetFramework})";

    private static string FormatDiagnosticLocation(CheckDiagnostic diag)
    {
        if (string.IsNullOrEmpty(diag.FilePath))
        {
            return "<unknown>";
        }

        if (diag.Line <= 0)
        {
            return diag.FilePath;
        }

        return diag.Column > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{diag.FilePath}({diag.Line},{diag.Column})")
            : string.Create(CultureInfo.InvariantCulture, $"{diag.FilePath}({diag.Line})");
    }

    private static string FormatSeverityBreakdown(int errors, int warnings, int notes)
    {
        var parts = new List<string>(3);
        if (errors > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{errors} error(s)"));
        }

        if (warnings > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{warnings} warning(s)"));
        }

        if (notes > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{notes} note(s)"));
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "0";
    }

    private static void WriteSummaryJson(Utf8JsonWriter writer, CheckSummary summary)
    {
        writer.WriteStartObject();
        writer.WriteNumber("total", summary.Total);
        writer.WriteNumber("errors", summary.Errors);
        writer.WriteNumber("warnings", summary.Warnings);
        writer.WriteNumber("notes", summary.Notes);
        writer.WriteNumber("runs", summary.RunCount);
        WriteRuleCountsJson(writer, "byRule", summary.ByRule);
        WriteProjectCountsJson(writer, "byProject", summary.ByProject);
        writer.WriteEndObject();
    }

    private static void WriteRuleCountsJson(
        Utf8JsonWriter writer,
        string propertyName,
        IReadOnlyList<RuleCountSummary> rules)
    {
        writer.WriteStartArray(propertyName);
        foreach (RuleCountSummary rule in rules)
        {
            writer.WriteStartObject();
            writer.WriteString("ruleId", rule.RuleId);
            writer.WriteNumber("count", rule.Count);
            writer.WriteNumber("errors", rule.Errors);
            writer.WriteNumber("warnings", rule.Warnings);
            writer.WriteNumber("notes", rule.Notes);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteProjectCountsJson(
        Utf8JsonWriter writer,
        string propertyName,
        IReadOnlyList<ProjectCountSummary> projects)
    {
        writer.WriteStartArray(propertyName);
        foreach (ProjectCountSummary proj in projects)
        {
            writer.WriteStartObject();
            writer.WriteString("project", proj.Project);
            writer.WriteString("targetFramework", proj.TargetFramework);
            writer.WriteNumber("count", proj.Count);
            writer.WriteNumber("errors", proj.Errors);
            writer.WriteNumber("warnings", proj.Warnings);
            writer.WriteNumber("notes", proj.Notes);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private readonly record struct ProjectKey(string ProjectUpper, string TfmUpper);
}
