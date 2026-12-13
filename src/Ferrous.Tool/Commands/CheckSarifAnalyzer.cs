using System.Text.Json;
using System.Text.Json.Nodes;
using Ferrous.Results;

namespace Ferrous.Tool.Commands;

internal static class CheckSarifAnalyzer
{
    internal const string TfmSeparator = "__tfm__";
    internal const string IdSeparator = "__id__";

    private static readonly JsonSerializerOptions SarifJsonOptions = new() { WriteIndented = true };

    public static bool MatchesRuleFilter(string ruleId, IReadOnlyList<string> ruleFilters)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return false;
        }

        if (ruleFilters.Count == 0)
        {
            return ruleId.StartsWith("FE", StringComparison.OrdinalIgnoreCase);
        }

        foreach (string filter in ruleFilters)
        {
            if (string.IsNullOrWhiteSpace(filter))
            {
                continue;
            }

            if (filter is "*" || filter.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (ruleId.StartsWith(filter, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static (string Project, string TargetFramework) ParseSarifFileName(string fileNameWithoutExtension)
    {
        string trimmed = fileNameWithoutExtension;
        int idSep = trimmed.LastIndexOf(IdSeparator, StringComparison.Ordinal);
        if (idSep >= 0)
        {
            trimmed = trimmed[..idSep];
        }

        int tfmSep = trimmed.LastIndexOf(TfmSeparator, StringComparison.Ordinal);
        if (tfmSep >= 0)
        {
            string project = trimmed[..tfmSep];
            string tfm = trimmed[(tfmSep + TfmSeparator.Length)..];
            return (string.IsNullOrWhiteSpace(project) ? "unknown" : project, tfm);
        }

        return (string.IsNullOrWhiteSpace(trimmed) ? "unknown" : trimmed, string.Empty);
    }

    public static Result<SarifAnalysisResult, string> LoadSarifDirectory(
        string sarifTempDir,
        string baseDir,
        IReadOnlyList<string> ruleFilters,
        bool collectMergedRuns)
    {
        var diagnostics = new List<CheckDiagnostic>();
        JsonArray? mergedRuns = collectMergedRuns ? new JsonArray() : null;
        int rawRunCount = 0;
        bool hasNonFerrousBuildErrors = false;
        string normalizedBaseDir = CheckPathNormalizer.NormalizeBaseDir(baseDir);

        string[] files = Directory.Exists(sarifTempDir)
            ? [.. Directory.EnumerateFiles(sarifTempDir, "*.sarif").OrderBy(static p => p, StringComparer.Ordinal)]
            : [];

        foreach (string file in files)
        {
            (string fileProject, string fileTfm) = ParseSarifFileName(Path.GetFileNameWithoutExtension(file));
            Result<JsonNode, string> parsedResult = ParseSarifJsonFile(file);
            if (!parsedResult.TryGetOk(out JsonNode? parsed))
            {
                string error = parsedResult.TryGetErr(out string? err) ? err : "Unknown JSON parse error.";
                return Result.Err<SarifAnalysisResult, string>(error);
            }

            if (parsed is not JsonObject || parsed["runs"] is not JsonArray runs)
            {
                continue;
            }

            foreach (JsonNode? run in runs)
            {
                if (run is not JsonObject runObj)
                {
                    continue;
                }

                rawRunCount++;
                (string project, string tfm) = ResolveRunIdentity(runObj, fileProject, fileTfm);
                var ctx = new RunContext(BuildRuleCatalog(runObj), project, tfm, normalizedBaseDir, ruleFilters, IsBaseline: false);
                hasNonFerrousBuildErrors |= ExtractRunDiagnostics(runObj, ctx, diagnostics);

                if (mergedRuns is not null)
                {
                    mergedRuns.Add(CloneRunForMergedSarif(runObj, ctx));
                }
            }
        }

        CheckSummary summary = CheckReportFormatter.BuildSummary(diagnostics, rawRunCount);
        return Result.Ok<SarifAnalysisResult, string>(
            new SarifAnalysisResult(rawRunCount, hasNonFerrousBuildErrors, diagnostics, summary, mergedRuns));
    }

    public static Result<bool, string> WriteMergedSarif(string outputPath, JsonArray mergedRuns)
    {
        try
        {
            var root = new JsonObject
            {
                ["$schema"] = "https://json.schemastore.org/sarif-2.1.0.json",
                ["version"] = "2.1.0",
                ["runs"] = (JsonArray)mergedRuns.DeepClone(),
            };

            string? parentDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            File.WriteAllText(outputPath, root.ToJsonString(SarifJsonOptions));
            return Result.Ok<bool, string>(true);
        }
        catch (IOException ex)
        {
            return Result.Err<bool, string>($"Failed to write SARIF file '{outputPath}': {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return Result.Err<bool, string>($"Failed to write SARIF file '{outputPath}': {ex.Message}");
        }
    }

    public static Result<List<CheckDiagnostic>, string> LoadBaselineSarif(
        string baselinePath,
        string baseDir,
        IReadOnlyList<string> ruleFilters)
    {
        if (!File.Exists(baselinePath))
        {
            return Result.Err<List<CheckDiagnostic>, string>($"Baseline SARIF file '{baselinePath}' does not exist.");
        }

        Result<JsonNode, string> parsedResult = ParseSarifJsonFile(baselinePath);
        if (!parsedResult.TryGetOk(out JsonNode? parsed))
        {
            string error = parsedResult.TryGetErr(out string? err) ? err : "Unknown JSON parse error.";
            return Result.Err<List<CheckDiagnostic>, string>($"Baseline SARIF file '{baselinePath}' is invalid: {error}");
        }

        if (parsed is not JsonObject || parsed["runs"] is not JsonArray runs)
        {
            return Result.Err<List<CheckDiagnostic>, string>(
                $"Baseline SARIF file '{baselinePath}' is not a valid SARIF 2.1.0 document (missing 'runs' array).");
        }

        var diagnostics = new List<CheckDiagnostic>();
        string normalizedBaseDir = CheckPathNormalizer.NormalizeBaseDir(baseDir);

        foreach (JsonNode? run in runs)
        {
            if (run is not JsonObject runObj)
            {
                continue;
            }

            (string project, string tfm) = ResolveRunIdentity(runObj, "unknown", string.Empty);
            var ctx = new RunContext(BuildRuleCatalog(runObj), project, tfm, normalizedBaseDir, ruleFilters, IsBaseline: true);
            _ = ExtractRunDiagnostics(runObj, ctx, diagnostics);
        }

        return Result.Ok<List<CheckDiagnostic>, string>(diagnostics);
    }

    private static Result<JsonNode, string> ParseSarifJsonFile(string path)
    {
        try
        {
            string text = File.ReadAllText(path);
            JsonNode? node = JsonNode.Parse(text);
            return node is not null
                ? Result.Ok<JsonNode, string>(node)
                : Result.Err<JsonNode, string>("SARIF JSON document was null.");
        }
        catch (IOException ex)
        {
            return Result.Err<JsonNode, string>(ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Result.Err<JsonNode, string>(ex.Message);
        }
        catch (JsonException ex)
        {
            return Result.Err<JsonNode, string>(ex.Message);
        }
    }

    private static (string Project, string Tfm) ResolveRunIdentity(
        JsonObject runObj,
        string fallbackProject,
        string fallbackTfm)
    {
        JsonObject? props = runObj["properties"] as JsonObject;
        string? propProject = GetStringProperty(props, "ferrousProject");
        string? propTfm = GetStringProperty(props, "ferrousTargetFramework");

        return (
            string.IsNullOrWhiteSpace(propProject) ? fallbackProject : propProject,
            propTfm ?? fallbackTfm);
    }

    private static RuleCatalog BuildRuleCatalog(JsonObject runObj)
    {
        var byIndex = new List<(string? Id, string? DefaultLevel)>();
        var defaultLevelById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (runObj["tool"]?["driver"]?["rules"] is not JsonArray rules)
        {
            return new RuleCatalog(byIndex, defaultLevelById);
        }

        foreach (JsonNode? ruleNode in rules)
        {
            if (ruleNode is not JsonObject ruleObj)
            {
                byIndex.Add((null, null));
                continue;
            }

            string? id = GetStringProperty(ruleObj, "id");
            string? defaultLevel = GetStringProperty(ruleObj["defaultConfiguration"] as JsonObject, "level");
            byIndex.Add((id, defaultLevel));

            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(defaultLevel))
            {
                defaultLevelById[id] = defaultLevel;
            }
        }

        return new RuleCatalog(byIndex, defaultLevelById);
    }

    private static bool ExtractRunDiagnostics(JsonObject runObj, RunContext ctx, List<CheckDiagnostic> output)
    {
        bool hasNonFerrousBuildError = false;
        if (runObj["results"] is not JsonArray results)
        {
            return false;
        }

        foreach (JsonNode? item in results)
        {
            if (item is not JsonObject resultObj || IsSuppressed(resultObj) || IsNonFailureKind(resultObj))
            {
                continue;
            }

            string? ruleId = ResolveRuleId(resultObj, ctx.Catalog);
            if (string.IsNullOrWhiteSpace(ruleId))
            {
                continue;
            }

            string level = ResolveLevel(resultObj, ruleId, ctx.Catalog);
            if (level.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (level.Equals("error", StringComparison.OrdinalIgnoreCase) &&
                !ruleId.StartsWith("FE", StringComparison.OrdinalIgnoreCase))
            {
                hasNonFerrousBuildError = true;
            }

            if (!MatchesRuleFilter(ruleId, ctx.RuleFilters))
            {
                continue;
            }

            (string? uri, int line, int column) = ExtractLocation(resultObj);
            string? stampedRelPath = GetStringProperty(resultObj["properties"] as JsonObject, "ferrousRelativePath");
            (string filePath, string? rawAbsPath) = CheckPathNormalizer.ResolveDiagnosticPath(stampedRelPath, uri, ctx.BaseDir, ctx.IsBaseline);
            JsonObject? messageObj = resultObj["message"] as JsonObject;
            string message = GetStringProperty(messageObj, "text")
                ?? GetStringProperty(messageObj, "markdown")
                ?? string.Empty;

            output.Add(new CheckDiagnostic(ruleId, level, ctx.Project, ctx.Tfm, filePath, line, column, message, rawAbsPath));
        }

        return hasNonFerrousBuildError;
    }

    private static JsonObject CloneRunForMergedSarif(JsonObject runObj, RunContext ctx)
    {
        var cloned = (JsonObject)runObj.DeepClone();
        JsonObject props = cloned["properties"] as JsonObject ?? new JsonObject();
        props["ferrousProject"] = ctx.Project;
        props["ferrousTargetFramework"] = ctx.Tfm;
        cloned["properties"] = props;

        if (cloned["results"] is not JsonArray results)
        {
            return cloned;
        }

        var filteredResults = new JsonArray();
        bool filterRules = ctx.RuleFilters.Count > 0;

        foreach (JsonNode? item in results)
        {
            if (item is not JsonObject resultObj)
            {
                continue;
            }

            string? ruleId = ResolveRuleId(resultObj, ctx.Catalog);
            if (filterRules && (string.IsNullOrWhiteSpace(ruleId) || !MatchesRuleFilter(ruleId, ctx.RuleFilters)))
            {
                continue;
            }

            (string? uri, _, _) = ExtractLocation(resultObj);
            (string relPath, _) = CheckPathNormalizer.ResolveDiagnosticPath(null, uri, ctx.BaseDir, isBaseline: false);
            if (!string.IsNullOrEmpty(relPath))
            {
                JsonObject resProps = resultObj["properties"] as JsonObject ?? new JsonObject();
                resProps["ferrousRelativePath"] = relPath;
                resultObj["properties"] = resProps;
            }

            filteredResults.Add(resultObj.DeepClone());
        }

        cloned["results"] = filteredResults;
        return cloned;
    }

    private static bool IsNonFailureKind(JsonObject resultObj)
    {
        string? kind = GetStringProperty(resultObj, "kind");
        return !string.IsNullOrWhiteSpace(kind) && !kind.Equals("fail", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveRuleId(JsonObject resultObj, RuleCatalog catalog)
    {
        string? direct = GetStringProperty(resultObj, "ruleId")
            ?? GetStringProperty(resultObj["rule"] as JsonObject, "id");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        if (TryGetIntProperty(resultObj, "ruleIndex", out int ruleIndex) &&
            ruleIndex >= 0 &&
            ruleIndex < catalog.ByIndex.Count)
        {
            return catalog.ByIndex[ruleIndex].Id;
        }

        return null;
    }

    private static string ResolveLevel(JsonObject resultObj, string ruleId, RuleCatalog catalog)
    {
        string? explicitLevel = GetStringProperty(resultObj, "level");
        if (!string.IsNullOrWhiteSpace(explicitLevel))
        {
            return explicitLevel;
        }

        if (TryGetIntProperty(resultObj, "ruleIndex", out int ruleIndex) &&
            ruleIndex >= 0 &&
            ruleIndex < catalog.ByIndex.Count &&
            catalog.ByIndex[ruleIndex].DefaultLevel is { Length: > 0 } indexedLevel)
        {
            return indexedLevel;
        }

        if (catalog.DefaultLevelById.TryGetValue(ruleId, out string? defaultLevel))
        {
            return defaultLevel;
        }

        return "warning";
    }

    private static bool IsSuppressed(JsonObject resultObj)
    {
        if (resultObj["suppressions"] is JsonArray suppressions)
        {
            foreach (JsonNode? entry in suppressions)
            {
                if (entry is not JsonObject suppObj)
                {
                    continue;
                }

                string? status = GetStringProperty(suppObj, "status");
                if (string.IsNullOrWhiteSpace(status) || status.Equals("accepted", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return resultObj["properties"] is JsonObject props &&
            props["isSuppressedInSource"] is JsonValue val &&
            val.TryGetValue(out bool suppressed) &&
            suppressed;
    }

    private static (string? Uri, int Line, int Column) ExtractLocation(JsonObject resultObj)
    {
        if (resultObj["locations"] is not JsonArray { Count: > 0 } locations ||
            locations[0] is not JsonObject firstLoc)
        {
            return (null, 0, 0);
        }

        if (firstLoc["physicalLocation"] is JsonObject physical)
        {
            string? uri = GetStringProperty(physical["artifactLocation"] as JsonObject, "uri");
            JsonObject? region = physical["region"] as JsonObject;
            return (uri, GetIntProperty(region, "startLine"), GetIntProperty(region, "startColumn"));
        }

        if (firstLoc["resultFile"] is JsonObject resultFile)
        {
            string? uri = GetStringProperty(resultFile, "uri");
            JsonObject? region = resultFile["region"] as JsonObject;
            return (uri, GetIntProperty(region, "startLine"), GetIntProperty(region, "startColumn"));
        }

        return (null, 0, 0);
    }

    private static string? GetStringProperty(JsonObject? obj, string propertyName)
        => obj is not null && obj[propertyName] is JsonValue value && value.TryGetValue(out string? text)
            ? text
            : null;

    private static int GetIntProperty(JsonObject? obj, string propertyName)
        => TryGetIntProperty(obj, propertyName, out int number) ? number : 0;

    private static bool TryGetIntProperty(JsonObject? obj, string propertyName, out int number)
    {
        if (obj is not null && obj[propertyName] is JsonValue value && value.TryGetValue(out number))
        {
            return true;
        }

        number = 0;
        return false;
    }

    private sealed record RuleCatalog(
        List<(string? Id, string? DefaultLevel)> ByIndex,
        Dictionary<string, string> DefaultLevelById);

    private sealed record RunContext(
        RuleCatalog Catalog,
        string Project,
        string Tfm,
        string BaseDir,
        IReadOnlyList<string> RuleFilters,
        bool IsBaseline);
}
