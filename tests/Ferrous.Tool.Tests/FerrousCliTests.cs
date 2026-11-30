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
