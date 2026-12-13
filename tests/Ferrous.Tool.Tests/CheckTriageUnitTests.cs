using System.Text.Json.Nodes;
using Ferrous.Results;
using Ferrous.Tool.Commands;
using Xunit;

namespace Ferrous.Tool.Tests;

public sealed class CheckTriageUnitTests
{
    [Fact]
    public void ParseArgs_ValidatesAndNormalizesAllOptionsIncludingInlineEqualsSyntax()
    {
        Result<CheckOptions, string> parsed = CheckCommand.ParseArgs(
            [
                "MySolution.sln",
                "--strict",
                "--warn-only",
                "--embed-attributes",
                "--no-restore",
                "--no-relax-tests",
                "--summary",
                "-c=Release",
                "--sarif=out.sarif",
                "--baseline=base.sarif",
                "--rules=FE05*, fe0407, FE05",
                "--rules", "FE0400",
                "--format=json",
            ]);

        Assert.True(parsed.TryGetOk(out CheckOptions? opts));
        Assert.NotNull(opts);
        Assert.Equal("MySolution.sln", opts.TargetPath);
        Assert.True(opts.Pedantic);
        Assert.True(opts.WarnOnly);
        Assert.True(opts.EmbedAttributes);
        Assert.True(opts.NoRestore);
        Assert.False(opts.RelaxTests);
        Assert.True(opts.Summary);
        Assert.False(opts.ShowHelp);
        Assert.Equal("Release", opts.Configuration);
        Assert.Equal("out.sarif", opts.SarifPath);
        Assert.Equal("base.sarif", opts.BaselinePath);
        Assert.Equal(CheckOutputFormat.Json, opts.Format);
        Assert.Equal(["FE05", "fe0407", "FE0400"], opts.Rules);

        Result<CheckOptions, string> helpParsed = CheckCommand.ParseArgs(["--help"]);
        Assert.True(helpParsed.TryGetOk(out CheckOptions? helpOpts));
        Assert.True(helpOpts!.ShowHelp);

        Result<CheckOptions, string> wildcardParsed = CheckCommand.ParseArgs(["--rules", "**"]);
        Assert.True(wildcardParsed.TryGetOk(out CheckOptions? wildOpts));
        Assert.Equal(["*"], wildOpts!.Rules);
    }

    [Theory]
    [InlineData("--configuration")]
    [InlineData("-c")]
    [InlineData("--sarif")]
    [InlineData("--baseline")]
    [InlineData("--rules")]
    [InlineData("--format")]
    public void ParseArgs_MissingOptionValue_ReturnsError(string flag)
    {
        Result<CheckOptions, string> parsed = CheckCommand.ParseArgs([flag]);
        Assert.True(parsed.TryGetErr(out string? err));
        Assert.Contains("requires", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseArgs_RejectsUnknownFlagsDuplicateTargetsAndFlagAsValue()
    {
        Result<CheckOptions, string> unknownFlag = CheckCommand.ParseArgs(["--pendantic"]);
        Assert.True(unknownFlag.TryGetErr(out string? unknownErr));
        Assert.Contains("Unknown option '--pendantic'", unknownErr, StringComparison.Ordinal);

        Result<CheckOptions, string> extraTarget = CheckCommand.ParseArgs(["A.csproj", "B.csproj"]);
        Assert.True(extraTarget.TryGetErr(out string? extraErr));
        Assert.Contains("Unexpected extra target path", extraErr, StringComparison.Ordinal);

        Result<CheckOptions, string> flagAsValue = CheckCommand.ParseArgs(["--rules", "--summary"]);
        Assert.True(flagAsValue.TryGetErr(out string? valueErr));
        Assert.Contains("requires", valueErr, StringComparison.OrdinalIgnoreCase);

        Result<CheckOptions, string> badFormat = CheckCommand.ParseArgs(["--format", "xml"]);
        Assert.True(badFormat.TryGetErr(out string? formatErr));
        Assert.Contains("Unsupported --format", formatErr, StringComparison.Ordinal);

        Result<CheckOptions, string> emptyRules = CheckCommand.ParseArgs(["--rules", " , , "]);
        Assert.True(emptyRules.TryGetErr(out string? rulesErr));
        Assert.Contains("did not contain any valid rule", rulesErr, StringComparison.Ordinal);

        Result<CheckOptions, string> textFormat = CheckCommand.ParseArgs(["--format", "text"]);
        Assert.True(textFormat.TryGetOk(out CheckOptions? ok));
        Assert.Equal(CheckOutputFormat.Text, ok!.Format);
    }

    [Fact]
    public void MatchesRuleFilter_HandlesDefaultExactPrefixWildcardAndBlankTokens()
    {
        Assert.True(CheckSarifAnalyzer.MatchesRuleFilter("FE0407", []));
        Assert.False(CheckSarifAnalyzer.MatchesRuleFilter("CS0168", []));
        Assert.False(CheckSarifAnalyzer.MatchesRuleFilter("", []));

        Assert.True(CheckSarifAnalyzer.MatchesRuleFilter("FE0501", ["", "FE05"]));
        Assert.True(CheckSarifAnalyzer.MatchesRuleFilter("FE0407", ["FE05", "fe0407"]));
        Assert.False(CheckSarifAnalyzer.MatchesRuleFilter("FE0408", ["FE05", "FE0407"]));

        Assert.True(CheckSarifAnalyzer.MatchesRuleFilter("CS0168", ["*"]));
        Assert.True(CheckSarifAnalyzer.MatchesRuleFilter("CA1822", ["all"]));
    }

    [Fact]
    public void ParseSarifFileName_HandlesDottedProjectTargetFrameworkAndHashId()
    {
        (string proj1, string tfm1) = CheckSarifAnalyzer.ParseSarifFileName("My.App.Core__tfm__net10.0-windows__id__12345678");
        Assert.Equal("My.App.Core", proj1);
        Assert.Equal("net10.0-windows", tfm1);

        (string proj2, string tfm2) = CheckSarifAnalyzer.ParseSarifFileName("SingleTfm__tfm____id__99");
        Assert.Equal("SingleTfm", proj2);
        Assert.Equal(string.Empty, tfm2);

        (string proj3, string tfm3) = CheckSarifAnalyzer.ParseSarifFileName("LegacyFile");
        Assert.Equal("LegacyFile", proj3);
        Assert.Equal(string.Empty, tfm3);
    }

    [Fact]
    public void PathNormalizer_HandlesRootDirsHashCharactersWindowsPathsAndEncodedUris()
    {
        // Root path normalization must preserve '/' rather than collapsing to empty string.
        string root = CheckPathNormalizer.NormalizeBaseDir(Path.GetPathRoot(Path.GetTempPath()) ?? "/");
        Assert.False(string.IsNullOrEmpty(root));

        // Raw paths containing '#' must not be truncated as URI fragments.
        (string hashRel, string? hashAbs) = CheckPathNormalizer.ResolveDiagnosticPath(
            null,
            "/home/alice/C#App/Worker.cs",
            "/home/alice",
            isBaseline: true);
        Assert.Equal("C#App/Worker.cs", hashRel);
        Assert.Equal("/home/alice/C#App/Worker.cs", hashAbs);

        // Windows raw path on Linux/macOS must retain RawAbsolutePath for cross-machine matching.
        (string winPath, string? winAbs) = CheckPathNormalizer.ResolveDiagnosticPath(
            null,
            @"C:\Users\alice\repo\src\LibA\Worker.cs",
            "/home/bob/repo",
            isBaseline: true);
        Assert.Equal("C:/Users/alice/repo/src/LibA/Worker.cs", winPath);
        Assert.Equal("C:/Users/alice/repo/src/LibA/Worker.cs", winAbs);

        // Percent-encoded & './'-prefixed relative URIs normalize cleanly.
        (string relEncoded, _) = CheckPathNormalizer.ResolveDiagnosticPath(
            null,
            "./src/My%20App/Worker.cs",
            "/home/bob/repo",
            isBaseline: true);
        Assert.Equal("src/My App/Worker.cs", relEncoded);

        // Stamped ferrousRelativePath retains fallback path for cross-directory suffix matching.
        (string stampedPath, string? stampedFallback) = CheckPathNormalizer.ResolveDiagnosticPath(
            "src/LibA/Worker.cs",
            "file:///home/alice/repo/src/LibA/Worker.cs",
            "/home/bob/repo/src/LibA",
            isBaseline: true);
        Assert.Equal("src/LibA/Worker.cs", stampedPath);
        Assert.NotNull(stampedFallback);
        Assert.True(CheckPathNormalizer.IsPathSuffixMatch(stampedFallback!, "Worker.cs"));
    }

    [Fact]
    public void NormalizeFingerprintMessage_NormalizesLineNumbersWithoutClobberingWords()
    {
        string msg1 = "use of moved value 'buf': value moved into 'Send()' at line 14; help: reassign";
        string msg2 = "use of moved value 'buf': value moved into 'Send()' at line 29; help: reassign";
        Assert.Equal(
            CheckBaselineMatcher.NormalizeFingerprintMessage(msg1),
            CheckBaselineMatcher.NormalizeFingerprintMessage(msg2));

        Assert.Equal("online 5 stays line14", CheckBaselineMatcher.NormalizeFingerprintMessage("online 5 stays line14"));
        Assert.Equal(string.Empty, CheckBaselineMatcher.NormalizeFingerprintMessage(string.Empty));
    }

    [Fact]
    public void IsPathSuffixMatch_RespectsPathSegmentBoundariesAndBackslashes()
    {
        Assert.True(CheckBaselineMatcher.IsPathSuffixMatch("/home/alice/repo/src/LibA/Worker.cs", "src/LibA/Worker.cs"));
        Assert.True(CheckBaselineMatcher.IsPathSuffixMatch(@"C:\alice\repo\src\LibA\Worker.cs", "../LibA/Worker.cs"));
        Assert.True(CheckBaselineMatcher.IsPathSuffixMatch("src/LibA/Worker.cs", "./src/LibA/Worker.cs"));
        Assert.False(CheckBaselineMatcher.IsPathSuffixMatch("/home/alice/repo/src/LibA/MyWorker.cs", "Worker.cs"));
        Assert.False(CheckBaselineMatcher.IsPathSuffixMatch("", "Worker.cs"));
    }

    [Fact]
    public void BaselineMatcher_TwoPassMultiset_PinsExactLineAndToleratesShiftsAndCrossMachinePaths()
    {
        List<CheckDiagnostic> baseline =
        [
            new("FE0407", "warning", "LibA", "net10.0", "src/Worker.cs", 10, 5, "avoid async void"),
            new("FE0200", "error", "LibA", "net10.0", "src/Moved.cs", 20, 9, "moved at line 14"),
            new("FE0501", "warning", "LibB", "net10.0", "/home/alice/repo/src/LibB/State.cs", 8, 5, "mutable static", "/home/alice/repo/src/LibB/State.cs"),
            new("FE0406", "warning", "LibA", "net10.0", "src/Old.cs", 3, 1, "resolved issue"),
        ];

        List<CheckDiagnostic> current =
        [
            new("FE0407", "warning", "LibA", "net10.0", "src/Worker.cs", 50, 5, "avoid async void"),
            new("FE0407", "warning", "LibA", "net10.0", "src/Worker.cs", 10, 5, "avoid async void"),
            new("FE0200", "error", "LibA", "net10.0", "src/Moved.cs", 28, 9, "moved at line 22"),
            new("FE0501", "warning", "LibB", "net10.0", "src/LibB/State.cs", 12, 5, "mutable static", "/home/bob/repo/src/LibB/State.cs"),
        ];

        BaselineComparison diff = CheckBaselineMatcher.Compare("baseline.sarif", baseline, current, runCount: 2);

        Assert.Equal(4, diff.BaselineTotal);
        Assert.Equal(3, diff.BaselinedCount);
        Assert.Equal(1, diff.ResolvedCount);
        CheckDiagnostic onlyNew = Assert.Single(diff.NewDiagnostics);
        Assert.Equal("FE0407", onlyNew.RuleId);
        Assert.Equal(50, onlyNew.Line);
    }

    [Fact]
    public void BaselineMatcher_DisambiguatesSiblingFilesAndScopesByTargetFramework()
    {
        // Sibling files with identical names & line numbers in reversed order must not steal each other.
        List<CheckDiagnostic> siblingBaseline =
        [
            new("FE0407", "warning", "LibB", "net10.0", "src/LibB/Worker.cs", 10, 5, "avoid async void", "/Users/alice/repo/src/LibB/Worker.cs"),
            new("FE0407", "warning", "LibA", "net10.0", "src/LibA/Worker.cs", 10, 5, "avoid async void", "/Users/alice/repo/src/LibA/Worker.cs"),
        ];
        List<CheckDiagnostic> siblingCurrent =
        [
            new("FE0407", "warning", "LibA", "net10.0", "Worker.cs", 10, 5, "avoid async void", "/home/bob/repo/src/LibA/Worker.cs"),
            new("FE0407", "warning", "LibB", "net10.0", "../LibB/Worker.cs", 10, 5, "avoid async void", "/home/bob/repo/src/LibB/Worker.cs"),
        ];

        BaselineComparison siblingDiff = CheckBaselineMatcher.Compare("base.sarif", siblingBaseline, siblingCurrent, runCount: 2);
        Assert.Empty(siblingDiff.NewDiagnostics);
        Assert.Equal(2, siblingDiff.BaselinedCount);
        Assert.Equal(0, siblingDiff.ResolvedCount);

        // Multi-TFM scoping: resolving net10.0 must NOT hide a newly introduced net11.0 diagnostic.
        List<CheckDiagnostic> tfmBaseline =
        [
            new("FE0407", "warning", "MyLib", "net10.0", "Worker.cs", 10, 5, "avoid async void"),
        ];
        List<CheckDiagnostic> tfmCurrent =
        [
            new("FE0407", "warning", "MyLib", "net11.0", "Worker.cs", 80, 5, "avoid async void"),
        ];

        BaselineComparison tfmDiff = CheckBaselineMatcher.Compare("base.sarif", tfmBaseline, tfmCurrent, runCount: 2);
        Assert.Single(tfmDiff.NewDiagnostics);
        Assert.Equal("net11.0", tfmDiff.NewDiagnostics[0].TargetFramework);
        Assert.Equal(1, tfmDiff.ResolvedCount);
    }

    [Fact]
    public void SarifAnalyzer_EnforcesSarif21SpecSuppressionsKindsLevelsAndRuleIndex()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-sarif-unit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string filePath = Path.Combine(dir, "My.App__tfm__net10.0__id__42.sarif");
            string sourceUri = new Uri(Path.Combine(dir, "Program.cs")).AbsoluteUri;
            File.WriteAllText(filePath, $$"""
                {
                  "version": "2.1.0",
                  "runs": [
                    {
                      "tool": {
                        "driver": {
                          "name": "csc",
                          "rules": [
                            { "id": "CS1002", "defaultConfiguration": { "level": "error" } },
                            { "id": "FE0408", "defaultConfiguration": { "level": "warning" } }
                          ]
                        }
                      },
                      "results": [
                        {
                          "ruleId": "FE0407",
                          "level": "warning",
                          "suppressions": [ { "kind": "external", "status": "rejected" } ],
                          "message": { "text": "rejected suppression stays active" },
                          "locations": [
                            { "physicalLocation": { "artifactLocation": { "uri": "{{sourceUri}}" }, "region": { "startLine": 12, "startColumn": 4 } } }
                          ]
                        },
                        {
                          "ruleIndex": 1,
                          "message": { "markdown": "resolved via ruleIndex and resultFile" },
                          "locations": [
                            { "resultFile": { "uri": "./Sub%20Dir/Helper.cs", "region": { "startLine": 18 } } }
                          ]
                        },
                        {
                          "ruleId": "FE0501",
                          "level": "warning",
                          "message": { "text": "accepted suppression ignored" },
                          "suppressions": [ { "kind": "inSource", "status": "accepted" } ]
                        },
                        {
                          "ruleId": "FE0502",
                          "level": "none",
                          "message": { "text": "level none ignored" }
                        },
                        {
                          "ruleId": "FE0503",
                          "kind": "pass",
                          "message": { "text": "kind pass ignored" }
                        },
                        {
                          "ruleIndex": 0,
                          "message": { "text": "; expected" }
                        }
                      ]
                    }
                  ]
                }
                """);

            // Non-object JSON file in temp dir must not crash LoadSarifDirectory.
            File.WriteAllText(Path.Combine(dir, "ignored.sarif"), "[]");

            Result<SarifAnalysisResult, string> result =
                CheckSarifAnalyzer.LoadSarifDirectory(dir, dir, [], collectMergedRuns: true);

            Assert.True(result.TryGetOk(out SarifAnalysisResult? analysis));
            Assert.NotNull(analysis);
            Assert.Equal(1, analysis.RawRunCount);
            Assert.True(analysis.HasNonFerrousBuildErrors);
            Assert.Equal(2, analysis.Diagnostics.Count);

            Assert.Equal("FE0407", analysis.Diagnostics[0].RuleId);
            Assert.Equal("Program.cs", analysis.Diagnostics[0].FilePath);

            Assert.Equal("FE0408", analysis.Diagnostics[1].RuleId);
            Assert.Equal("warning", analysis.Diagnostics[1].Level);
            Assert.Equal("Sub Dir/Helper.cs", analysis.Diagnostics[1].FilePath);
            Assert.Equal("resolved via ruleIndex and resultFile", analysis.Diagnostics[1].Message);

            string mergedOut = Path.Combine(dir, "merged.sarif");
            Assert.True(CheckSarifAnalyzer.WriteMergedSarif(mergedOut, analysis.MergedRuns!).IsOk);

            JsonNode? mergedNode = JsonNode.Parse(File.ReadAllText(mergedOut));
            Assert.NotNull(mergedNode);
            JsonObject runProps = Assert.IsType<JsonObject>(mergedNode["runs"]?[0]?["properties"]);
            Assert.Equal("My.App", runProps["ferrousProject"]?.GetValue<string>());
            Assert.Equal("net10.0", runProps["ferrousTargetFramework"]?.GetValue<string>());

            // Valid JSON baseline missing 'runs' returns an error.
            string noRunsPath = Path.Combine(dir, "noruns.sarif");
            File.WriteAllText(noRunsPath, "{}");
            Result<List<CheckDiagnostic>, string> noRunsResult = CheckSarifAnalyzer.LoadBaselineSarif(noRunsPath, dir, []);
            Assert.True(noRunsResult.TryGetErr(out string? noRunsErr));
            Assert.Contains("missing 'runs' array", noRunsErr, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void TargetsBuilder_EmitsCompilerVisiblePropertiesWarningsNotAsErrorsAndEscaping()
    {
        string analyzersDir = Path.Combine(AppContext.BaseDirectory, "analyzers");

        CheckOptions normal = new(".", false, false, false, false, true, null, null, false, null, [], CheckOutputFormat.Text);
        Assert.Null(CheckTargetsBuilder.BuildOverrideGlobalConfigContent(analyzersDir, normal));

        CheckOptions pedanticFiltered = new(".", true, false, false, false, false, null, null, false, null, ["FE05", "FE0435"], CheckOutputFormat.Text);
        string? cfg = CheckTargetsBuilder.BuildOverrideGlobalConfigContent(analyzersDir, pedanticFiltered);
        Assert.NotNull(cfg);
        Assert.Contains("global_level = 20", cfg, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0501.severity = error", cfg, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0435.severity = error", cfg, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0407.severity = none", cfg, StringComparison.Ordinal);

        CheckOptions excludedOptIn = new(".", true, false, false, false, true, null, null, false, null, ["FE05"], CheckOutputFormat.Text);
        string? optInCfg = CheckTargetsBuilder.BuildOverrideGlobalConfigContent(analyzersDir, excludedOptIn);
        Assert.Contains("dotnet_diagnostic.FE0435.severity = none", optInCfg!, StringComparison.Ordinal);

        CheckOptions baselineMode = new(".", true, false, false, false, true, null, null, false, "base.sarif", [], CheckOutputFormat.Text);
        string targetsXml = CheckTargetsBuilder.BuildInjectionTargetsContent(analyzersDir, baselineMode, "/tmp/a;b$c");
        Assert.Contains("<CompilerVisibleProperty Include=\"IsAotCompatible\" />", targetsXml, StringComparison.Ordinal);
        Assert.Contains("<CompilerVisibleProperty Include=\"FerrousPedantic\" />", targetsXml, StringComparison.Ordinal);
        Assert.Contains("<FerrousPedantic>true</FerrousPedantic>", targetsXml, StringComparison.Ordinal);
        Assert.Contains("<CodeAnalysisTreatWarningsAsErrors>false</CodeAnalysisTreatWarningsAsErrors>", targetsXml, StringComparison.Ordinal);
        Assert.Contains("<WarningsNotAsErrors>$(WarningsNotAsErrors);", targetsXml, StringComparison.Ordinal);
        Assert.Contains("a%3Bb%24c", targetsXml, StringComparison.Ordinal);

        Assert.Equal("a%25b%3Bc%24d%40e%28f%29&amp;&lt;g&gt;", CheckTargetsBuilder.EscapeMsBuildAndXml("a%b;c$d@e(f)&<g>"));
    }

    [Fact]
    public void ReportFormatter_FormatsAllTextAndJsonVariantsCleanly()
    {
        List<CheckDiagnostic> diags =
        [
            new("FE0407", "warning", "LibA", "net10.0", "Worker.cs", 7, 12, "avoid async void"),
            new("FE0501", "error", "LibB", "net11.0", "State.cs", 5, 0, "mutable static"),
            new("FE0501", "note", "libb", "NET11.0", "", 0, 0, "info note"),
            new("FE0406", "warning", "LibC", "", "NoLine.cs", 0, 0, "no line number"),
        ];

        CheckSummary summary = CheckReportFormatter.BuildSummary(diags, runCount: 2);
        // Case-insensitive project merge combines LibB (net11.0) and libb (NET11.0).
        Assert.Equal(3, summary.ByProject.Count);
        Assert.Equal(1, summary.Notes);

        var analysis = new SarifAnalysisResult(2, HasNonFerrousBuildErrors: false, diags, summary);
        var baseline = new BaselineComparison(
            "base.sarif",
            2,
            1,
            1,
            [diags[0], diags[1], diags[2], diags[3]],
            CheckReportFormatter.BuildSummary(diags, 2));
        CheckOptions opts = new(".", true, false, false, false, true, null, null, true, "base.sarif", ["FE04", "FE05"], CheckOutputFormat.Json);

        string text = CheckReportFormatter.FormatTextReport(opts, buildSucceeded: true, fatalBuildFailure: false, rawBuildOutput: string.Empty, analysis, baseline);
        Assert.Contains("4 new, 1 baselined, 1 resolved", text, StringComparison.Ordinal);
        Assert.Contains("Worker.cs(7,12)", text, StringComparison.Ordinal);
        Assert.Contains("State.cs(5):", text, StringComparison.Ordinal);
        Assert.Contains("<unknown>:", text, StringComparison.Ordinal);
        Assert.Contains("NoLine.cs: warning FE0406", text, StringComparison.Ordinal);
        Assert.Contains("[LibC]", text, StringComparison.Ordinal);

        // Pedantic --summary failure lists error diagnostics AND notes count in header.
        CheckOptions pedanticSummaryOpts = new(".", true, false, false, false, true, null, null, true, null, [], CheckOutputFormat.Text);
        string pedanticText = CheckReportFormatter.FormatTextReport(pedanticSummaryOpts, buildSucceeded: false, fatalBuildFailure: false, rawBuildOutput: string.Empty, analysis, baseline: null);
        Assert.Contains("Errors:", pedanticText, StringComparison.Ordinal);
        Assert.Contains("State.cs(5): error FE0501", pedanticText, StringComparison.Ordinal);
        Assert.Contains("1 note(s)", pedanticText, StringComparison.Ordinal);

        // JSON report + JSON error helper.
        string json = CheckReportFormatter.FormatJsonReport(opts, passed: false, buildSucceeded: false, rawBuildOutput: "CS1002 error", analysis, baseline);
        JsonNode? parsed = JsonNode.Parse(json);
        Assert.NotNull(parsed);
        Assert.False(parsed["passed"]?.GetValue<bool>());
        Assert.False(parsed["buildSucceeded"]?.GetValue<bool>());
        Assert.Equal(4, parsed["summary"]?["total"]?.GetValue<int>());
        Assert.Equal(4, parsed["baseline"]?["newCount"]?.GetValue<int>());
        Assert.Equal("CS1002 error", parsed["buildOutput"]?.GetValue<string>());

        string jsonErr = CheckReportFormatter.FormatJsonError(opts, "boom");
        JsonNode? parsedErr = JsonNode.Parse(jsonErr);
        Assert.NotNull(parsedErr);
        Assert.False(parsedErr["passed"]?.GetValue<bool>());
        Assert.Equal("boom", parsedErr["error"]?.GetValue<string>());

        // Empty summary & fatal build failure fallbacks.
        var emptySummary = CheckReportFormatter.BuildSummary([], runCount: 1);
        var emptyAnalysis = new SarifAnalysisResult(1, false, [], emptySummary);
        CheckOptions summaryOpts = new(".", false, true, false, false, true, null, null, true, null, [], CheckOutputFormat.Text);
        string emptyText = CheckReportFormatter.FormatTextReport(summaryOpts, buildSucceeded: true, fatalBuildFailure: false, rawBuildOutput: string.Empty, emptyAnalysis, baseline: null);
        Assert.Contains("No matching diagnostics found.", emptyText, StringComparison.Ordinal);

        var fatalAnalysis = new SarifAnalysisResult(0, HasNonFerrousBuildErrors: true, [], CheckReportFormatter.BuildSummary([], 0));
        string emptyFatalText = CheckReportFormatter.FormatTextReport(summaryOpts, buildSucceeded: false, fatalBuildFailure: true, rawBuildOutput: string.Empty, fatalAnalysis, baseline: null);
        Assert.Equal("Build failed with no output.", emptyFatalText);
    }
}
