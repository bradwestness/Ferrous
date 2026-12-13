using System.Text.Json.Nodes;

namespace Ferrous.Tool.Commands;

internal enum CheckOutputFormat
{
    Text,
    Json,
}

internal sealed record CheckOptions(
    string TargetPath,
    bool Pedantic,
    bool WarnOnly,
    bool EmbedAttributes,
    bool NoRestore,
    bool RelaxTests,
    string? Configuration,
    string? SarifPath,
    bool Summary,
    string? BaselinePath,
    IReadOnlyList<string> Rules,
    CheckOutputFormat Format,
    bool ShowHelp = false);

internal sealed record CheckDiagnostic(
    string RuleId,
    string Level,
    string Project,
    string TargetFramework,
    string FilePath,
    int Line,
    int Column,
    string Message,
    string? RawAbsolutePath = null);

internal sealed record RuleCountSummary(
    string RuleId,
    int Count,
    int Errors,
    int Warnings,
    int Notes);

internal sealed record ProjectCountSummary(
    string Project,
    string TargetFramework,
    int Count,
    int Errors,
    int Warnings,
    int Notes);

internal sealed record CheckSummary(
    int Total,
    int Errors,
    int Warnings,
    int Notes,
    int RunCount,
    IReadOnlyList<RuleCountSummary> ByRule,
    IReadOnlyList<ProjectCountSummary> ByProject);

internal sealed record BaselineComparison(
    string BaselinePath,
    int BaselineTotal,
    int BaselinedCount,
    int ResolvedCount,
    IReadOnlyList<CheckDiagnostic> NewDiagnostics,
    CheckSummary NewSummary);

internal sealed record SarifAnalysisResult(
    int RawRunCount,
    bool HasNonFerrousBuildErrors,
    IReadOnlyList<CheckDiagnostic> Diagnostics,
    CheckSummary Summary,
    JsonArray? MergedRuns = null);
