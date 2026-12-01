using System.Text.Json;
using Ferrous.Tool;
using Xunit;

namespace Ferrous.Tool.Tests;

public sealed class AuditSuppressionAndFormatTests
{
    [Fact]
    public void AuditSuppressions_FlagsUnjustifiedPragmaAndSuppressMessage_AllowsJustified()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ferrous-audit-v28-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "App.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <Nullable>enable</Nullable>
                    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                    <AnalysisLevel>latest-recommended</AnalysisLevel>
                  </PropertyGroup>
                  <ItemGroup><PackageReference Include="Ferrous" Version="2.8.0" /></ItemGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(tempDir, "Sample.cs"), """
                using System.Diagnostics.CodeAnalysis;
                #pragma warning disable FE0401
                #pragma warning disable FE0406 // Valid justified comment
                public class Demo
                {
                    [SuppressMessage("Usage", "FE0402")]
                    public void Bad() { }

                    [SuppressMessage("Usage", "FE0402", Justification = "Documented sentinel state.")]
                    public void Good() { }
                }
                """);

            (int textCode, string textErr) = RunCli(["audit", tempDir, "--suppressions"]);
            Assert.NotEqual(0, textCode);
            Assert.Contains("Found 2 unjustified FE* suppression(s)", textErr, StringComparison.Ordinal);

            (int jsonCode, string jsonOut) = RunCli(["audit", tempDir, "--suppressions", "--format", "json"]);
            Assert.NotEqual(0, jsonCode);
            using JsonDocument jsonDoc = JsonDocument.Parse(jsonOut);
            Assert.False(jsonDoc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Equal(2, jsonDoc.RootElement.GetProperty("unjustifiedSuppressions").GetArrayLength());

            (int sarifCode, string sarifOut) = RunCli(["audit", tempDir, "--suppressions", "--format", "sarif"]);
            Assert.NotEqual(0, sarifCode);
            using JsonDocument sarifDoc = JsonDocument.Parse(sarifOut);
            Assert.Equal("2.1.0", sarifDoc.RootElement.GetProperty("version").GetString());
            Assert.True(sarifDoc.RootElement.GetProperty("runs")[0].GetProperty("results").GetArrayLength() >= 2);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void InitStrict_ConfiguresDirectoryBuildProps_AndPassesAudit()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ferrous-init-strict-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "App.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><PackageReference Include="Ferrous" Version="2.8.0" /></ItemGroup>
                </Project>
                """);

            (int initCode, string initOut) = RunCli(["init", tempDir, "--strict"]);
            Assert.Equal(0, initCode);
            Assert.Contains("Directory.Build.props", initOut, StringComparison.Ordinal);

            string propsText = File.ReadAllText(Path.Combine(tempDir, "Directory.Build.props"));
            Assert.Contains("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", propsText, StringComparison.Ordinal);
            Assert.Contains("<Nullable>enable</Nullable>", propsText, StringComparison.Ordinal);
            Assert.Contains("<FerrousPedantic>true</FerrousPedantic>", propsText, StringComparison.Ordinal);

            (int auditCode, string auditOut) = RunCli(["audit", tempDir, "--suppressions"]);
            Assert.Equal(0, auditCode);
            Assert.Contains("[PASS] Warnings treated as errors", auditOut, StringComparison.Ordinal);
            Assert.Contains("[PASS] No unjustified FE* suppressions found", auditOut, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void InitProps_UpdatesExistingDirectoryBuildProps_AndHandlesNoTrailingNewline()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ferrous-init-existing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, ".editorconfig"), "root = true");
            File.WriteAllText(Path.Combine(tempDir, "Directory.Build.props"), "<Project>\n  <PropertyGroup>\n    <LangVersion>latest</LangVersion>\n  </PropertyGroup>\n</Project>");

            (int code1, string out1) = RunCli(["init", tempDir, "--props"]);
            Assert.Equal(0, code1);
            Assert.Contains("Configured strict MSBuild properties", out1, StringComparison.Ordinal);

            string props = File.ReadAllText(Path.Combine(tempDir, "Directory.Build.props"));
            Assert.Contains("<LangVersion>latest</LangVersion>", props, StringComparison.Ordinal);
            Assert.Contains("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", props, StringComparison.Ordinal);
            Assert.DoesNotContain("<FerrousPedantic>true</FerrousPedantic>", props, StringComparison.Ordinal);

            (int code2, string out2) = RunCli(["init", tempDir, "--strict"]);
            Assert.Equal(0, code2);
            Assert.Contains("already contains Ferrous diagnostic settings", out2, StringComparison.Ordinal);
            string props2 = File.ReadAllText(Path.Combine(tempDir, "Directory.Build.props"));
            Assert.Contains("<FerrousPedantic>true</FerrousPedantic>", props2, StringComparison.Ordinal);

            string tempDir2 = Path.Combine(tempDir, "empty-props");
            Directory.CreateDirectory(tempDir2);
            File.WriteAllText(Path.Combine(tempDir2, "Directory.Build.props"), "<Project />");
            (int code3, _) = RunCli(["init", tempDir2, "--strict"]);
            Assert.Equal(0, code3);
            Assert.Contains("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", File.ReadAllText(Path.Combine(tempDir2, "Directory.Build.props")), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static (int ExitCode, string Output) RunCli(string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int code = FerrousCli.Run(args, stdout, stderr);
        string text = stderr.ToString();
        if (string.IsNullOrWhiteSpace(text))
        {
            text = stdout.ToString();
        }

        return (code, text);
    }
}
