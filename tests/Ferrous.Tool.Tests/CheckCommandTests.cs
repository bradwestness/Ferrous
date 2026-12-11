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
}
