using System.Text.Json.Nodes;
using Ferrous.Tool;
using Xunit;

namespace Ferrous.Tool.Tests;

public sealed class CheckCommandTests
{
    [Fact]
    public void Check_MissingPath_ReturnsError()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        string missing = Path.Combine(Path.GetTempPath(), $"ferrous-missing-{Guid.NewGuid():N}");
        int exit = FerrousCli.Run(["check", missing], stdout, stderr);

        Assert.Equal(1, exit);
        Assert.Contains("does not exist", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Check_ZeroDependencyProject_DetectsViolationsAndEnforcesPedanticAndSarif()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-check-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string csprojPath = Path.Combine(dir, "PlainLib.csproj");
            File.WriteAllText(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(dir, "Worker.cs"), """
                namespace PlainLib;

                public sealed class Worker
                {
                    public static int Counter;

                    public async void FireAndForget()
                    {
                        await Task.Yield();
                    }
                }
                """);

            // Default mode: emits FE0407 and FE0501 warnings without failing the build
            using var defaultOut = new StringWriter();
            using var defaultErr = new StringWriter();
            int defaultExit = FerrousCli.Run(["check", csprojPath, "-c", "Debug"], defaultOut, defaultErr);
            Assert.Equal(0, defaultExit);
            string defaultText = defaultOut.ToString();
            Assert.Contains("FE0407", defaultText, StringComparison.Ordinal);
            Assert.Contains("FE0501", defaultText, StringComparison.Ordinal);

            // Pedantic mode + SARIF: escalates FE* warnings to build errors and writes SARIF 2.1.0
            string sarifPath = Path.Combine(dir, "ferrous.sarif");
            using var pedanticOut = new StringWriter();
            using var pedanticErr = new StringWriter();
            int pedanticExit = FerrousCli.Run(
                ["check", csprojPath, "--pedantic", "--no-restore", "--no-relax-tests", "--sarif", sarifPath],
                pedanticOut,
                pedanticErr);

            Assert.Equal(1, pedanticExit);
            string combinedPedantic = pedanticOut.ToString() + pedanticErr.ToString();
            Assert.Contains("FE0407", combinedPedantic, StringComparison.Ordinal);
            Assert.Contains("FE0501", combinedPedantic, StringComparison.Ordinal);
            Assert.True(File.Exists(sarifPath));
            string sarifContent = File.ReadAllText(sarifPath);
            Assert.Contains("FE0407", sarifContent, StringComparison.Ordinal);
            Assert.Contains("FE0501", sarifContent, StringComparison.Ordinal);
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
    public void Check_EmbedAttributes_EnforcesMustUseWithoutFerrousCoreReference()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-check-embed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string csprojPath = Path.Combine(dir, "EmbedLib.csproj");
            File.WriteAllText(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(dir, "Token.cs"), """
                using Ferrous;

                namespace EmbedLib;

                public static class Token
                {
                    [MustUse("do not discard")]
                    public static int Issue() => 1;

                    public static void BadCaller()
                    {
                        Issue();
                    }
                }
                """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = FerrousCli.Run(
                ["check", dir, "--pedantic", "--embed-attributes"],
                stdout,
                stderr);

            Assert.Equal(1, exit);
            string combined = stdout.ToString() + stderr.ToString();
            Assert.Contains("FE0001", combined, StringComparison.Ordinal);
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
    public void Init_AnalyzersOnly_WritesZeroDependencyPropsIdempotently()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-init-analyzers-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            using var out1 = new StringWriter();
            using var err1 = new StringWriter();
            int exit1 = FerrousCli.Run(["init", dir, "--analyzers-only", "--strict"], out1, err1);
            Assert.Equal(0, exit1);
            Assert.Contains("Ferrous.Analyzers", out1.ToString(), StringComparison.Ordinal);

            string propsPath = Path.Combine(dir, "Directory.Build.props");
            Assert.True(File.Exists(propsPath));
            string props1 = File.ReadAllText(propsPath);
            Assert.Contains("Include=\"Ferrous.Analyzers\"", props1, StringComparison.Ordinal);
            Assert.Contains("PrivateAssets=\"all\"", props1, StringComparison.Ordinal);
            Assert.Contains("<FerrousPedantic>true</FerrousPedantic>", props1, StringComparison.Ordinal);

            // Second run on existing Directory.Build.props should be idempotent
            using var out2 = new StringWriter();
            using var err2 = new StringWriter();
            int exit2 = FerrousCli.Run(["init", dir, "--analyzers-only"], out2, err2);
            Assert.Equal(0, exit2);

            string props2 = File.ReadAllText(propsPath);
            int firstIdx = props2.IndexOf("Ferrous.Analyzers", StringComparison.Ordinal);
            int lastIdx = props2.LastIndexOf("Ferrous.Analyzers", StringComparison.Ordinal);
            Assert.Equal(firstIdx, lastIdx);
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
    public void Check_MultiProjectWithTreatWarningsAsErrors_WarnOnlyBuildsAllAndMergesSarif()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-check-multi-{Guid.NewGuid():N}");
        string libADir = Path.Combine(dir, "LibA");
        string libBDir = Path.Combine(dir, "LibB");
        Directory.CreateDirectory(libADir);
        Directory.CreateDirectory(libBDir);
        try
        {
            File.WriteAllText(Path.Combine(libADir, "LibA.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                  </PropertyGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(libADir, "SharedState.cs"), """
                namespace LibA;

                public static class SharedState
                {
                    public static int Counter;
                }
                """);

            string libBProj = Path.Combine(libBDir, "LibB.csproj");
            File.WriteAllText(libBProj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\LibA\LibA.csproj" />
                  </ItemGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(libBDir, "Consumer.cs"), """
                namespace LibB;

                public sealed class Consumer
                {
                    public async void RunAsync()
                    {
                        _ = LibA.SharedState.Counter;
                        await Task.Yield();
                    }
                }
                """);

            string mergedSarif = Path.Combine(dir, "out", "merged.sarif");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = FerrousCli.Run(
                ["check", libBProj, "--warn-only", "--sarif", mergedSarif],
                stdout,
                stderr);

            Assert.Equal(0, exit);
            Assert.True(File.Exists(mergedSarif));

            string sarifText = File.ReadAllText(mergedSarif);
            Assert.Contains("FE0501", sarifText, StringComparison.Ordinal);
            Assert.Contains("FE0407", sarifText, StringComparison.Ordinal);

            JsonNode? doc = JsonNode.Parse(sarifText);
            Assert.NotNull(doc);
            Assert.Equal("2.1.0", doc["version"]?.GetValue<string>());
            JsonArray runs = Assert.IsType<JsonArray>(doc["runs"]);
            Assert.True(runs.Count >= 2, $"Expected at least 2 merged SARIF runs, got {runs.Count}.");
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
    public void Run_WarnOnly_DowngradesErrorDefaultOwnershipRuleToWarningAndSucceeds()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-warnonly-fe0202-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string proj = Path.Combine(dir, "WarnOnlyDemo.csproj");
            File.WriteAllText(proj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                  </PropertyGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(dir, "Demo.cs"), """
                public sealed class Node
                {
                    public void Swap(ref Node other) { other = this; }
                    public static void Trigger(Node n) => n.Swap(ref n);
                }
                """);

            string sarif = Path.Combine(dir, "out.sarif");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = FerrousCli.Run(["check", proj, "--warn-only", "--sarif", sarif], stdout, stderr);

            Assert.Equal(0, exit);
            Assert.True(File.Exists(sarif));
            Assert.Contains("FE0202", File.ReadAllText(sarif), StringComparison.Ordinal);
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
    public void Check_RelativeProjectPath_Succeeds()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-rel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string originalCwd = Directory.GetCurrentDirectory();
        try
        {
            string proj = Path.Combine(dir, "RelDemo.csproj");
            File.WriteAllText(proj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(dir, "Clean.cs"), "public sealed class Clean { }\n");

            Directory.SetCurrentDirectory(Path.GetTempPath());
            string relPath = Path.Combine(Path.GetFileName(dir), "RelDemo.csproj");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = FerrousCli.Run(["check", relPath, "--warn-only"], stdout, stderr);

            Assert.Equal(0, exit);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Check_MultiProject_SummaryAndFormatJson_GroupsByRuleAndProject()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-check-summary-{Guid.NewGuid():N}");
        string libADir = Path.Combine(dir, "LibA");
        string libBDir = Path.Combine(dir, "LibB");
        Directory.CreateDirectory(libADir);
        Directory.CreateDirectory(libBDir);
        try
        {
            WriteMultiProjectFixture(libADir, libBDir, out string libBProj);

            using var sumOut = new StringWriter();
            using var sumErr = new StringWriter();
            int sumExit = FerrousCli.Run(["check", libBProj, "--warn-only", "--summary"], sumOut, sumErr);

            Assert.Equal(0, sumExit);
            string summaryText = sumOut.ToString();
            Assert.Contains("Ferrous Check Summary", summaryText, StringComparison.Ordinal);
            Assert.Contains("By Rule:", summaryText, StringComparison.Ordinal);
            Assert.Contains("FE0501", summaryText, StringComparison.Ordinal);
            Assert.Contains("FE0407", summaryText, StringComparison.Ordinal);
            Assert.Contains("By Project:", summaryText, StringComparison.Ordinal);
            Assert.Contains("LibA (net10.0)", summaryText, StringComparison.Ordinal);
            Assert.Contains("LibB (net10.0)", summaryText, StringComparison.Ordinal);

            using var jsonOut = new StringWriter();
            using var jsonErr = new StringWriter();
            int jsonExit = FerrousCli.Run(["check", libBProj, "--warn-only", "--no-restore", "--format", "json"], jsonOut, jsonErr);

            Assert.Equal(0, jsonExit);
            JsonNode? doc = JsonNode.Parse(jsonOut.ToString());
            Assert.NotNull(doc);
            Assert.True(doc["passed"]?.GetValue<bool>());
            Assert.True(doc["buildSucceeded"]?.GetValue<bool>());
            Assert.True(doc["summary"]?["total"]?.GetValue<int>() >= 2);
            JsonArray byRule = Assert.IsType<JsonArray>(doc["summary"]?["byRule"]);
            JsonArray byProject = Assert.IsType<JsonArray>(doc["summary"]?["byProject"]);
            Assert.Contains(byRule, n => n?["ruleId"]?.GetValue<string>() == "FE0501");
            Assert.Contains(byRule, n => n?["ruleId"]?.GetValue<string>() == "FE0407");
            Assert.Contains(byProject, n => n?["project"]?.GetValue<string>() == "LibA");
            Assert.Contains(byProject, n => n?["project"]?.GetValue<string>() == "LibB");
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
    public void Check_RulesFilter_EnforcesOnlySelectedRulesAndFiltersSarifAndJson()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-check-rules-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string csprojPath = Path.Combine(dir, "RulesLib.csproj");
            File.WriteAllText(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(dir, "Worker.cs"), """
                namespace RulesLib;

                public sealed class Worker
                {
                    public static int Counter;

                    public async void FireAndForget()
                    {
                        await Task.Yield();
                    }
                }
                """);

            // Filtering to FE05 in --pedantic mode should fail ONLY on FE0501 and omit FE0407.
            using var fe05Out = new StringWriter();
            using var fe05Err = new StringWriter();
            int fe05Exit = FerrousCli.Run(
                ["check", csprojPath, "--pedantic", "--rules", "FE05", "--format", "json"],
                fe05Out,
                fe05Err);

            Assert.Equal(1, fe05Exit);
            Assert.Equal(string.Empty, fe05Err.ToString());
            JsonNode? fe05Json = JsonNode.Parse(fe05Out.ToString());
            Assert.NotNull(fe05Json);
            Assert.False(fe05Json["passed"]?.GetValue<bool>());
            Assert.False(fe05Json["buildSucceeded"]?.GetValue<bool>());
            Assert.True(fe05Json["pedantic"]?.GetValue<bool>());
            Assert.False(fe05Json["warnOnly"]?.GetValue<bool>());
            Assert.Null(fe05Json["baseline"]);
            JsonArray rulesFilter = Assert.IsType<JsonArray>(fe05Json["rulesFilter"]);
            Assert.Equal("FE05", Assert.Single(rulesFilter)?.GetValue<string>());
            Assert.True(fe05Json["summary"]?["errors"]?.GetValue<int>() >= 1);
            JsonArray fe05Diags = Assert.IsType<JsonArray>(fe05Json["diagnostics"]);
            Assert.NotEmpty(fe05Diags);
            Assert.All(fe05Diags, d => Assert.StartsWith("FE05", d?["ruleId"]?.GetValue<string>() ?? string.Empty, StringComparison.Ordinal));

            // Filtering to a rule not triggered in this project should pass in --pedantic mode.
            using var cleanOut = new StringWriter();
            using var cleanErr = new StringWriter();
            int cleanExit = FerrousCli.Run(
                ["check", csprojPath, "--pedantic", "--no-restore", "--rules", "FE0401", "--format", "json"],
                cleanOut,
                cleanErr);

            Assert.Equal(0, cleanExit);
            JsonNode? cleanJson = JsonNode.Parse(cleanOut.ToString());
            Assert.NotNull(cleanJson);
            Assert.True(cleanJson["passed"]?.GetValue<bool>());
            Assert.Equal(0, cleanJson["summary"]?["total"]?.GetValue<int>());

            // Filtered --sarif should only retain matching rule results.
            string filteredSarif = Path.Combine(dir, "fe0407.sarif");
            using var sarifOut = new StringWriter();
            using var sarifErr = new StringWriter();
            int sarifExit = FerrousCli.Run(
                ["check", csprojPath, "--warn-only", "--no-restore", "--rules", "FE0407", "--sarif", filteredSarif],
                sarifOut,
                sarifErr);

            Assert.Equal(0, sarifExit);
            JsonNode? filteredDoc = JsonNode.Parse(File.ReadAllText(filteredSarif));
            Assert.NotNull(filteredDoc);
            JsonArray filteredRuns = Assert.IsType<JsonArray>(filteredDoc["runs"]);
            List<string?> resultRuleIds =
            [
                .. filteredRuns
                    .SelectMany(static r => (r?["results"] as JsonArray) ?? [])
                    .Select(static res => res?["ruleId"]?.GetValue<string>()),
            ];
            Assert.Contains("FE0407", resultRuleIds);
            Assert.DoesNotContain("FE0501", resultRuleIds);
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
    public void Check_Baseline_IncrementalAdoptionFailsOnlyOnNewDiagnosticsOrBuildErrors()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-check-baseline-{Guid.NewGuid():N}");
        string libADir = Path.Combine(dir, "LibA");
        string libBDir = Path.Combine(dir, "LibB");
        Directory.CreateDirectory(libADir);
        Directory.CreateDirectory(libBDir);
        try
        {
            WriteMultiProjectFixture(libADir, libBDir, out string libBProj);
            string baselinePath = Path.Combine(dir, "ferrous-baseline.sarif");

            // Step 1: Capture baseline on multi-project repo with TreatWarningsAsErrors=true.
            using var capOut = new StringWriter();
            using var capErr = new StringWriter();
            int capExit = FerrousCli.Run(["check", libBProj, "--warn-only", "--sarif", baselinePath], capOut, capErr);
            Assert.Equal(0, capExit);
            Assert.True(File.Exists(baselinePath));

            // Step 2: Re-run with --pedantic --baseline -> passes with 0 new diagnostics.
            using var passOut = new StringWriter();
            using var passErr = new StringWriter();
            int passExit = FerrousCli.Run(
                ["check", libBProj, "--pedantic", "--no-restore", "--baseline", baselinePath, "--summary"],
                passOut,
                passErr);
            Assert.Equal(0, passExit);
            Assert.Contains("0 new", passOut.ToString(), StringComparison.Ordinal);
            Assert.Contains("No new diagnostics introduced", passOut.ToString(), StringComparison.Ordinal);

            // Step 3: Shift lines in LibA/SharedState.cs (no new violations) -> still passes!
            File.WriteAllText(Path.Combine(libADir, "SharedState.cs"), """
                // Added header comment
                // Second comment line
                // Third comment line
                namespace LibA;

                public static class SharedState
                {
                    public static int Counter;
                }
                """);

            using var shiftOut = new StringWriter();
            using var shiftErr = new StringWriter();
            int shiftExit = FerrousCli.Run(
                ["check", libBProj, "--pedantic", "--no-restore", "--baseline", baselinePath, "--format", "json"],
                shiftOut,
                shiftErr);
            Assert.Equal(0, shiftExit);
            JsonNode? shiftJson = JsonNode.Parse(shiftOut.ToString());
            Assert.NotNull(shiftJson);
            Assert.True(shiftJson["passed"]?.GetValue<bool>());
            Assert.Equal(0, shiftJson["baseline"]?["newCount"]?.GetValue<int>());

            // Step 4: Introduce a NEW violation in LibA -> --pedantic --baseline fails with 1 new diagnostic!
            File.WriteAllText(Path.Combine(libADir, "SharedState.cs"), """
                namespace LibA;

                public static class SharedState
                {
                    public static int Counter;

                    public static async void NewlyIntroduced()
                    {
                        await Task.Yield();
                    }
                }
                """);

            using var newOut = new StringWriter();
            using var newErr = new StringWriter();
            int newExit = FerrousCli.Run(
                ["check", libBProj, "--pedantic", "--no-restore", "--baseline", baselinePath, "--format", "json"],
                newOut,
                newErr);
            Assert.Equal(1, newExit);
            JsonNode? newJson = JsonNode.Parse(newOut.ToString());
            Assert.NotNull(newJson);
            Assert.False(newJson["passed"]?.GetValue<bool>());
            Assert.True(newJson["buildSucceeded"]?.GetValue<bool>());
            Assert.Equal(1, newJson["baseline"]?["newCount"]?.GetValue<int>());
            JsonArray newDiags = Assert.IsType<JsonArray>(newJson["diagnostics"]);
            Assert.Single(newDiags);
            Assert.Equal("FE0407", newDiags[0]?["ruleId"]?.GetValue<string>());

            // Step 5: --warn-only --baseline reports the new diagnostic but exits 0.
            using var warnOut = new StringWriter();
            using var warnErr = new StringWriter();
            int warnExit = FerrousCli.Run(
                ["check", libBProj, "--warn-only", "--no-restore", "--baseline", baselinePath],
                warnOut,
                warnErr);
            Assert.Equal(0, warnExit);
            Assert.Contains("1 new", warnOut.ToString(), StringComparison.Ordinal);

            // Step 6: Genuine C# syntax error MUST fail even with --baseline!
            File.WriteAllText(Path.Combine(libADir, "SharedState.cs"), """
                namespace LibA;
                public static class SharedState { public static int Broken =
                """);

            using var errOut = new StringWriter();
            using var errErr = new StringWriter();
            int errExit = FerrousCli.Run(
                ["check", libBProj, "--no-restore", "--baseline", baselinePath, "--format", "json"],
                errOut,
                errErr);
            Assert.Equal(1, errExit);
            JsonNode? errJson = JsonNode.Parse(errOut.ToString());
            Assert.NotNull(errJson);
            Assert.False(errJson["passed"]?.GetValue<bool>());
            Assert.False(errJson["buildSucceeded"]?.GetValue<bool>());
            Assert.False(string.IsNullOrWhiteSpace(errJson["buildOutput"]?.GetValue<string>()));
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
    public void Check_InvalidBaselineOrFormat_FailsFastWithClearError()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-check-invalid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            using var out1 = new StringWriter();
            using var err1 = new StringWriter();
            int exit1 = FerrousCli.Run(["check", dir, "--baseline", Path.Combine(dir, "nope.sarif")], out1, err1);
            Assert.Equal(1, exit1);
            Assert.Contains("does not exist", err1.ToString(), StringComparison.Ordinal);

            string badBaseline = Path.Combine(dir, "bad.sarif");
            File.WriteAllText(badBaseline, "{ not valid json");
            using var out2 = new StringWriter();
            using var err2 = new StringWriter();
            int exit2 = FerrousCli.Run(["check", dir, "--baseline", badBaseline], out2, err2);
            Assert.Equal(1, exit2);
            Assert.Contains("invalid", err2.ToString(), StringComparison.OrdinalIgnoreCase);

            using var out3 = new StringWriter();
            using var err3 = new StringWriter();
            int exit3 = FerrousCli.Run(["check", dir, "--format", "yaml"], out3, err3);
            Assert.Equal(1, exit3);
            Assert.Contains("Unsupported --format", err3.ToString(), StringComparison.Ordinal);

            // --baseline and --sarif pointing to the same file must fail fast (and emit valid JSON under --format json).
            string sameFile = Path.Combine(dir, "same.sarif");
            using var out4 = new StringWriter();
            using var err4 = new StringWriter();
            int exit4 = FerrousCli.Run(["check", dir, "--baseline", sameFile, "--sarif", sameFile, "--format", "json"], out4, err4);
            Assert.Equal(1, exit4);
            Assert.Equal(string.Empty, err4.ToString());
            JsonNode? sameErrJson = JsonNode.Parse(out4.ToString());
            Assert.NotNull(sameErrJson);
            Assert.False(sameErrJson["passed"]?.GetValue<bool>());
            Assert.Contains("cannot point to the same file", sameErrJson["error"]?.GetValue<string>() ?? string.Empty, StringComparison.Ordinal);

            // --help returns exit 0 with check usage.
            using var helpOut = new StringWriter();
            using var helpErr = new StringWriter();
            Assert.Equal(0, FerrousCli.Run(["check", "--help"], helpOut, helpErr));
            Assert.Contains("--baseline", helpOut.ToString(), StringComparison.Ordinal);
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
    public void Check_MultiTfmSuppressionsWarningsAsErrorsAndResolvedBaseline_WorkEndToEnd()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-check-e2e-{Guid.NewGuid():N}");
        string subDir = Path.Combine(dir, "SubProj");
        Directory.CreateDirectory(subDir);
        try
        {
            string csprojPath = Path.Combine(subDir, "MultiLib.csproj");
            File.WriteAllText(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <WarningsAsErrors>FE0407</WarningsAsErrors>
                  </PropertyGroup>
                </Project>
                """);

            string workerPath = Path.Combine(subDir, "Worker.cs");
            File.WriteAllText(workerPath, """
                namespace MultiLib;

                public sealed class Worker
                {
                    public static int Counter;

                #pragma warning disable FE0407 // justified suppression test
                    public async void SuppressedAsync()
                    {
                        await Task.Yield();
                    }
                #pragma warning restore FE0407

                    public async void ActiveAsync()
                    {
                        await Task.Yield();
                    }
                }
                """);

            // Capture baseline with --warn-only (must relax <WarningsAsErrors>FE0407</WarningsAsErrors> across both TFMs).
            string baselinePath = Path.Combine(dir, "multi-baseline.sarif");
            using var capOut = new StringWriter();
            using var capErr = new StringWriter();
            int capExit = FerrousCli.Run(["check", csprojPath, "--warn-only", "--sarif", baselinePath, "--format", "json"], capOut, capErr);
            Assert.Equal(0, capExit);
            JsonNode? capJson = JsonNode.Parse(capOut.ToString());
            Assert.NotNull(capJson);
            JsonArray byProject = Assert.IsType<JsonArray>(capJson["summary"]?["byProject"]);
            Assert.Contains(byProject, p => p?["targetFramework"]?.GetValue<string>() == "net10.0");
            Assert.Contains(byProject, p => p?["targetFramework"]?.GetValue<string>() == "net11.0");
            // Suppressed FE0407 must not be counted: only ActiveAsync (1 per TFM = 2) + Counter (1 per TFM = 2) = 4.
            Assert.Equal(4, capJson["summary"]?["total"]?.GetValue<int>());

            // Fix ActiveAsync so 2 baselined diagnostics are resolved (1 per TFM).
            File.WriteAllText(workerPath, """
                namespace MultiLib;

                public sealed class Worker
                {
                    public static int Counter;

                #pragma warning disable FE0407 // justified suppression test
                    public async void SuppressedAsync()
                    {
                        await Task.Yield();
                    }
                #pragma warning restore FE0407

                    public async Task ActiveAsync()
                    {
                        await Task.Yield();
                    }
                }
                """);

            using var resOut = new StringWriter();
            using var resErr = new StringWriter();
            int resExit = FerrousCli.Run(
                ["check", csprojPath, "--pedantic", "--no-restore", "--baseline", baselinePath, "--format", "json"],
                resOut,
                resErr);
            Assert.Equal(0, resExit);
            JsonNode? resJson = JsonNode.Parse(resOut.ToString());
            Assert.NotNull(resJson);
            Assert.True(resJson["passed"]?.GetValue<bool>());
            Assert.Equal(0, resJson["baseline"]?["newCount"]?.GetValue<int>());
            Assert.Equal(2, resJson["baseline"]?["baselinedCount"]?.GetValue<int>());
            Assert.Equal(2, resJson["baseline"]?["resolvedCount"]?.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private static void WriteMultiProjectFixture(string libADir, string libBDir, out string libBProj)
    {
        File.WriteAllText(Path.Combine(libADir, "LibA.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
              </PropertyGroup>
            </Project>
            """);

        File.WriteAllText(Path.Combine(libADir, "SharedState.cs"), """
            namespace LibA;

            public static class SharedState
            {
                public static int Counter;
            }
            """);

        libBProj = Path.Combine(libBDir, "LibB.csproj");
        File.WriteAllText(libBProj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\LibA\LibA.csproj" />
              </ItemGroup>
            </Project>
            """);

        File.WriteAllText(Path.Combine(libBDir, "Consumer.cs"), """
            namespace LibB;

            public sealed class Consumer
            {
                public async void RunAsync()
                {
                    _ = LibA.SharedState.Counter;
                    await Task.Yield();
                }
            }
            """);
    }
}
