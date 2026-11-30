using Ferrous.Tool;
using Xunit;

namespace Ferrous.Tool.Tests;

public sealed class BenchCommandTests
{
    [Fact]
    public void BenchDryRunFindsBenchmarkProjectAndAppliesFilter()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ferrous-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string csproj = Path.Combine(dir, "MyBench.csproj");
            File.WriteAllText(
                csproj,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <PackageReference Include="BenchmarkDotNet" />
                  </ItemGroup>
                </Project>
                """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = FerrousCli.Run(["bench", dir, "--filter", "*Result*", "--dry-run"], stdout, stderr);

            Assert.Equal(0, exit);
            string output = stdout.ToString();
            Assert.Contains("MyBench.csproj", output, StringComparison.Ordinal);
            Assert.Contains("-c Release", output, StringComparison.Ordinal);
            Assert.Contains("--filter \"*Result*\"", output, StringComparison.Ordinal);

            using var explicitOut = new StringWriter();
            using var explicitErr = new StringWriter();
            int explicitExit = FerrousCli.Run(["bench", csproj, "--dry-run"], explicitOut, explicitErr);
            Assert.Equal(0, explicitExit);
            Assert.Contains("--filter *", explicitOut.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BenchReportsMissingProjectAndUnknownFlags()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ferrous-nobench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int missingExit = FerrousCli.Run(["bench", dir, "--dry-run"], stdout, stderr);
            Assert.Equal(1, missingExit);
            Assert.Contains("No BenchmarkDotNet project found", stderr.ToString(), StringComparison.Ordinal);

            using var flagOut = new StringWriter();
            using var flagErr = new StringWriter();
            int flagExit = FerrousCli.Run(["bench", "--bogus"], flagOut, flagErr);
            Assert.Equal(1, flagExit);

            using var noPathOut = new StringWriter();
            using var noPathErr = new StringWriter();
            int noPathExit = FerrousCli.Run(["bench", Path.Combine(dir, "does-not-exist"), "--dry-run"], noPathOut, noPathErr);
            Assert.Equal(1, noPathExit);

            string badProj = Path.Combine(dir, "BadBench.csproj");
            File.WriteAllText(badProj, "<Project>BenchmarkDotNet</Project>");
            using var runOut = new StringWriter();
            using var runErr = new StringWriter();
            int runExit = FerrousCli.Run(["bench", badProj], runOut, runErr);
            Assert.Equal(1, runExit);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
