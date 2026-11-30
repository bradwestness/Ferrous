using Ferrous.Tool;
using Xunit;

namespace Ferrous.Tool.Tests;

public sealed class FerrousCliTests : IDisposable
{
    private readonly string _tempDir;

    public FerrousCliTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ferrous-tool-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void HelpAndUnknownCommand_ReturnExpectedExitCodes()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(0, FerrousCli.Run(["--help"], stdout, stderr));
        Assert.Contains("dotnet fe expand", stdout.ToString(), StringComparison.Ordinal);

        Assert.Equal(1, FerrousCli.Run(["bogus"], stdout, stderr));
        Assert.Contains("Unknown command 'bogus'", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Expand_GeneratesUnionSourceAndSupportsTypeFilter()
    {
        string csFile = Path.Combine(_tempDir, "Shapes.cs");
        File.WriteAllText(csFile, """
            using Ferrous;

            namespace Sample;

            [DiscriminatedUnion]
            public readonly partial struct Shape
            {
                public static partial Shape Circle(double radius);
                public static partial Shape Empty();
            }
            """);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int code = FerrousCli.Run(["expand", csFile, "--type", "Shape"], stdout, stderr);

        Assert.Equal(0, code);
        Assert.Contains("public enum Kind : byte", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("public static partial Shape Circle", stdout.ToString(), StringComparison.Ordinal);

        using var emptyOut = new StringWriter();
        using var emptyErr = new StringWriter();
        Assert.Equal(1, FerrousCli.Run(["expand", csFile, "--type", "DoesNotExist"], emptyOut, emptyErr));
    }

    [Fact]
    public void Graph_EmitsMermaidAndTextAndFlagsUnreachableStates()
    {
        string csFile = Path.Combine(_tempDir, "States.cs");
        File.WriteAllText(csFile, """
            using Ferrous;

            [Typestate(IsInitial = true)]
            public sealed class Draft
            {
                [ConsumesSelf]
                public Published Publish() => new Published();
            }

            [Typestate(IsTerminal = true)]
            public sealed class Published { }

            [Typestate]
            public sealed class Orphan { }
            """);

        using var mermaidOut = new StringWriter();
        using var mermaidErr = new StringWriter();
        Assert.Equal(0, FerrousCli.Run(["graph", _tempDir], mermaidOut, mermaidErr));
        string mermaid = mermaidOut.ToString();
        Assert.Contains("stateDiagram-v2", mermaid, StringComparison.Ordinal);
        Assert.Contains("[*] --> Draft", mermaid, StringComparison.Ordinal);
        Assert.Contains("Draft --> Published : Publish()", mermaid, StringComparison.Ordinal);
        Assert.Contains("Published --> [*]", mermaid, StringComparison.Ordinal);
        Assert.Contains("warning: unreachable non-initial typestate(s): Orphan", mermaid, StringComparison.Ordinal);
        Assert.Contains("warning: non-terminal dead-end typestate(s): Orphan", mermaid, StringComparison.Ordinal);

        using var textOut = new StringWriter();
        using var textErr = new StringWriter();
        Assert.Equal(0, FerrousCli.Run(["graph", _tempDir, "--format", "text"], textOut, textErr));
        string text = textOut.ToString();
        Assert.Contains("Draft [initial]", text, StringComparison.Ordinal);
        Assert.Contains("Published [terminal]", text, StringComparison.Ordinal);
        Assert.Contains("Draft --(Publish())--> Published", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Init_CreatesStrictEditorConfigAndIsIdempotent()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(0, FerrousCli.Run(["init", _tempDir, "--strict"], stdout, stderr));
        string editorConfig = File.ReadAllText(Path.Combine(_tempDir, ".editorconfig"));
        Assert.Contains("dotnet_diagnostic.FE0001.severity = error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0202.severity = error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0303.severity = error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0404.severity = error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0409.severity = error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0417.severity = error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0418.severity = error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0419.severity = error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0500.severity = error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0501.severity = error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.FE0502.severity = error", editorConfig, StringComparison.Ordinal);

        // Second run is a clean idempotent no-op
        using var secondOut = new StringWriter();
        Assert.Equal(0, FerrousCli.Run(["init", _tempDir], secondOut, stderr));
        Assert.Contains("already contains", secondOut.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Audit_PassesOnStrictProjectAndFailsWhenMissingHygiene()
    {
        string csproj = Path.Combine(_tempDir, "App.csproj");
        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        using var failOut = new StringWriter();
        using var failErr = new StringWriter();
        Assert.Equal(1, FerrousCli.Run(["audit", _tempDir], failOut, failErr));
        Assert.Contains("[FAIL] Nullable", failErr.ToString(), StringComparison.Ordinal);

        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                <AnalysisLevel>latest-recommended</AnalysisLevel>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Ferrous" Version="1.0.2" />
              </ItemGroup>
            </Project>
            """);

        using var passOut = new StringWriter();
        using var passErr = new StringWriter();
        Assert.Equal(0, FerrousCli.Run(["audit", _tempDir], passOut, passErr));
        Assert.Contains("[PASS] Nullable", passOut.ToString(), StringComparison.Ordinal);
        Assert.Contains("[PASS] Ferrous", passOut.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ExpandNewtype_GraphWrite_AndAuditPackages_WorkEndToEnd()
    {
        // 1. Expand [Newtype] + JSON converter
        string newtypeFile = Path.Combine(_tempDir, "Ids.cs");
        File.WriteAllText(newtypeFile, """
            using System;
            using Ferrous;

            [Newtype(typeof(Guid))]
            public readonly partial struct OrderId;
            """);

        using var expandOut = new StringWriter();
        using var expandErr = new StringWriter();
        Assert.Equal(0, FerrousCli.Run(["expand", newtypeFile, "--type", "OrderId"], expandOut, expandErr));
        Assert.Contains("OrderIdJsonConverter", expandOut.ToString(), StringComparison.Ordinal);

        // 2. Graph --write updates embedded Mermaid markers
        string stateFile = Path.Combine(_tempDir, "Flow.cs");
        File.WriteAllText(stateFile, """
            using Ferrous;

            [Typestate(IsInitial = true)]
            public sealed class Open
            {
                [ConsumesSelf]
                public Closed Close() => new Closed();
            }

            [Typestate(IsTerminal = true)]
            public sealed class Closed { }
            """);

        string docFile = Path.Combine(_tempDir, "FLOW.md");
        File.WriteAllText(docFile, "# Flow\n\n<!-- ferrous:graph:start -->\nold\n<!-- ferrous:graph:end -->\n");
        using var graphOut = new StringWriter();
        using var graphErr = new StringWriter();
        Assert.Equal(0, FerrousCli.Run(["graph", stateFile, "--write", docFile], graphOut, graphErr));
        string updatedDoc = File.ReadAllText(docFile);
        Assert.Contains("Open --> Closed : Close()", updatedDoc, StringComparison.Ordinal);
        Assert.Contains("Closed --> [*]", updatedDoc, StringComparison.Ordinal);

        // 3. Audit --packages --allow-licenses
        string csproj = Path.Combine(_tempDir, "Pkg.csproj");
        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                <PackageLicenseExpression>MIT</PackageLicenseExpression>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Ferrous" Version="1.4.0" />
              </ItemGroup>
            </Project>
            """);

        using var pkgPassOut = new StringWriter();
        using var pkgPassErr = new StringWriter();
        Assert.Equal(0, FerrousCli.Run(["audit", _tempDir, "--packages", "--allow-licenses", "MIT,Apache-2.0"], pkgPassOut, pkgPassErr));
        Assert.Contains("SPDX license allowlist satisfied", pkgPassOut.ToString(), StringComparison.Ordinal);

        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                <PackageLicenseExpression>GPL-3.0-only</PackageLicenseExpression>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Ferrous" Version="1.*" />
              </ItemGroup>
            </Project>
            """);

        using var pkgFailOut = new StringWriter();
        using var pkgFailErr = new StringWriter();
        Assert.Equal(1, FerrousCli.Run(["audit", _tempDir, "--packages", "--allow-licenses", "MIT"], pkgFailOut, pkgFailErr));
        Assert.Contains("Floating package versions", pkgFailErr.ToString(), StringComparison.Ordinal);
        Assert.Contains("Disallowed SPDX license", pkgFailErr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ErrorHandling_MissingArgsAndInvalidPathsReturnExitCode1()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        string missingDir = Path.Combine(_tempDir, "does-not-exist");

        Assert.Equal(1, FerrousCli.Run(["expand"], stdout, stderr));
        Assert.Equal(1, FerrousCli.Run(["expand", missingDir], stdout, stderr));
        Assert.Equal(1, FerrousCli.Run(["expand", _tempDir], stdout, stderr));
        Assert.Equal(1, FerrousCli.Run(["graph"], stdout, stderr));
        Assert.Equal(1, FerrousCli.Run(["graph", _tempDir, "--format", "xml"], stdout, stderr));
        Assert.Equal(1, FerrousCli.Run(["graph", missingDir], stdout, stderr));
        Assert.Equal(1, FerrousCli.Run(["init", missingDir], stdout, stderr));
        Assert.Equal(1, FerrousCli.Run(["audit", missingDir], stdout, stderr));
        Assert.Equal(1, FerrousCli.Run(["audit", _tempDir], stdout, stderr));
    }
}
