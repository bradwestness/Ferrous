using Xunit;

namespace Ferrous.Tool.Tests;

public sealed class FerrousDocsAndAuditTests
{
    [Fact]
    public void DocTest_RunsXmlAndMarkdownSnippets_IncludingNoRunIgnoreAndCompileFail()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-doctest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Sample.cs"), """
                namespace Demo;

                /// <summary>Adds one.</summary>
                /// <example>
                /// <code>
                /// var ok = Result.Ok&lt;int, string&gt;(41).Map(static x => x + 1);
                /// if (ok.AssertOk() != 42) throw new Exception("bad");
                /// </code>
                /// </example>
                public static class Sample
                {
                }
                """);

            File.WriteAllText(Path.Combine(dir, "Guide.md"), """
                # Guide

                ```csharp
                var opt = Option.Some("hi");
                _ = opt.AssertSome();
                ```

                ```csharp no_run
                using Ferrous;
                public static class CompileOnly { public static int X => 1; }
                ```

                ```csharp ignore
                this is not even valid C#
                ```

                ```csharp compile_fail(FE0200)
                using Ferrous;
                public static class MovedDemo
                {
                    public static void Take([Consuming] string s) { }
                    public static void Run()
                    {
                        var x = "a";
                        Take(x);
                        _ = x.Length;
                    }
                }
                ```
                """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exitCode = FerrousCli.Run(["doctest", dir], stdout, stderr);

            Assert.Equal(0, exitCode);
            string output = stdout.ToString();
            Assert.Contains("4 passed, 0 failed, 1 skipped", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DocTest_ReturnsNonZeroWhenSnippetFailsAtRuntimeOrCompileTime()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-doctest-fail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Broken.md"), """
                ```csharp
                throw new InvalidOperationException("doc failure");
                ```
                """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exitCode = FerrousCli.Run(["doctest", dir], stdout, stderr);

            Assert.Equal(1, exitCode);
            Assert.Contains("doc failure", stderr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TestCommand_NoDotnetTest_RunsDocTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-testcmd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Doc.md"), """
                ```csharp
                _ = Result.Ok<int, string>(1).AssertOk();
                ```
                """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exitCode = FerrousCli.Run(["test", dir, "--no-dotnet-test"], stdout, stderr);

            Assert.Equal(0, exitCode);
            Assert.Contains("1 passed, 0 failed", stdout.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DocCommand_GeneratesStaticHtmlSiteWithUnionsNewtypesAndTypestateMermaid()
    {
        string srcDir = Path.Combine(Path.GetTempPath(), $"ferrous-doc-src-{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"ferrous-doc-out-{Guid.NewGuid():N}");
        Directory.CreateDirectory(srcDir);
        try
        {
            File.WriteAllText(Path.Combine(srcDir, "Domain.cs"), """
                using Ferrous;

                namespace Acme.Domain;

                /// <summary>Strongly typed order identifier.</summary>
                [Newtype(typeof(int))]
                public readonly partial struct OrderId;

                /// <summary>Payment outcome union.</summary>
                [DiscriminatedUnion]
                public readonly partial struct PaymentResult
                {
                    /// <summary>Payment succeeded.</summary>
                    public static partial PaymentResult Paid(OrderId id);

                    /// <summary>Payment declined.</summary>
                    public static partial PaymentResult Declined(string reason);
                }

                /// <summary>Draft state of an order.</summary>
                [Typestate(IsInitial = true)]
                public sealed class DraftOrder
                {
                    /// <summary>Submits the order.</summary>
                    [ConsumesSelf]
                    public SubmittedOrder Submit() => new();
                }

                /// <summary>Submitted terminal state.</summary>
                [Typestate(IsTerminal = true)]
                public sealed class SubmittedOrder
                {
                }

                /// <summary>Priority level.</summary>
                public enum Priority
                {
                    /// <summary>Low priority.</summary>
                    Low,
                    /// <summary>High priority.</summary>
                    High,
                }
                """);

            string logoSrc = Path.Combine(srcDir, "brand.png");
            File.WriteAllBytes(logoSrc, [0x89, 0x50, 0x4E, 0x47]);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exitCode = FerrousCli.Run(["doc", srcDir, "--output", outDir, "--title", "Acme Docs", "--logo", logoSrc], stdout, stderr);

            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(Path.Combine(outDir, "index.html")));
            Assert.Single(Directory.GetFiles(outDir, "styles.*.css"));
            Assert.Single(Directory.GetFiles(outDir, "search.*.js"));
            Assert.True(File.Exists(Path.Combine(outDir, "search.json")));
            Assert.True(File.Exists(Path.Combine(outDir, "logo.png")));

            string indexHtml = File.ReadAllText(Path.Combine(outDir, "index.html"));
            Assert.Contains("Acme Docs", indexHtml, StringComparison.Ordinal);
            Assert.Contains("brand-logo", indexHtml, StringComparison.Ordinal);
            Assert.Contains("rel=\"icon\" href=\"logo.png\"", indexHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("<strong>Fe</strong>", indexHtml, StringComparison.Ordinal);
            Assert.Contains("DraftOrder --&gt; SubmittedOrder", indexHtml, StringComparison.Ordinal);
            Assert.Contains("aria-label=\"API Outline\"", indexHtml, StringComparison.Ordinal);
            Assert.Contains("id=\"theme-toggle\"", indexHtml, StringComparison.Ordinal);
            Assert.Contains("localStorage.getItem(\"theme\")", indexHtml, StringComparison.Ordinal);

            string unionHtml = File.ReadAllText(Path.Combine(outDir, "Acme.Domain.PaymentResult.html"));
            Assert.Contains("Discriminated Union Variants", unionHtml, StringComparison.Ordinal);
            Assert.Contains("Paid", unionHtml, StringComparison.Ordinal);

            string newtypeHtml = File.ReadAllText(Path.Combine(outDir, "Acme.Domain.OrderId.html"));
            Assert.Contains("Newtype Wrapper", newtypeHtml, StringComparison.Ordinal);
            Assert.Contains("int", newtypeHtml, StringComparison.Ordinal);
            Assert.Matches(@"Ferrous</a> v\d+\.\d+\.\d+", newtypeHtml);
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            if (Directory.Exists(outDir))
            {
                Directory.Delete(outDir, recursive: true);
            }
        }
    }

    [Fact]
    public void AuditCommand_LockfileSemVerAndAotFlags_PassAndFailAppropriately()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-audit-ext-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), """
                <Project>
                  <PropertyGroup>
                    <Nullable>enable</Nullable>
                    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                    <AnalysisLevel>latest-recommended</AnalysisLevel>
                    <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
                    <EnablePackageValidation>true</EnablePackageValidation>
                    <IsAotCompatible>true</IsAotCompatible>
                    <IsTrimmable>true</IsTrimmable>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(dir, "packages.lock.json"), "{ \"version\": 1 }");

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exitCode = FerrousCli.Run(["audit", dir, "--lockfile", "--semver", "--aot"], stdout, stderr);

            Assert.Equal(0, exitCode);
            string output = stdout.ToString();
            Assert.Contains("[PASS] Lockfile restore enabled", output, StringComparison.Ordinal);
            Assert.Contains("[PASS] packages.lock.json present", output, StringComparison.Ordinal);
            Assert.Contains("[PASS] Package SemVer validation enabled", output, StringComparison.Ordinal);
            Assert.Contains("[PASS] NativeAOT compatibility enabled", output, StringComparison.Ordinal);

            // Removing lockfile should fail --lockfile
            File.Delete(Path.Combine(dir, "packages.lock.json"));
            using var stdout2 = new StringWriter();
            using var stderr2 = new StringWriter();
            int failCode = FerrousCli.Run(["audit", dir, "--lockfile"], stdout2, stderr2);
            Assert.Equal(1, failCode);
            Assert.Contains("[FAIL] packages.lock.json present", stderr2.ToString(), StringComparison.Ordinal);

            // --cve on a directory with no project/sln fails cleanly via dotnet list package
            using var stdout3 = new StringWriter();
            using var stderr3 = new StringWriter();
            Assert.Equal(1, FerrousCli.Run(["audit", dir, "--cve"], stdout3, stderr3));
            Assert.Contains("NuGet CVE & deprecation check", stderr3.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DocTest_SingleFileAndEmptyAndCompileFailErrors_Covered()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-doctest-edge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // Empty directory => 0 doc-tests
            using var emptyOut = new StringWriter();
            using var emptyErr = new StringWriter();
            Assert.Equal(0, FerrousCli.Run(["doctest", dir], emptyOut, emptyErr));
            Assert.Contains("0 doc-tests found", emptyOut.ToString(), StringComparison.Ordinal);

            // Missing path => error
            using var missOut = new StringWriter();
            using var missErr = new StringWriter();
            Assert.Equal(1, FerrousCli.Run(["doctest", Path.Combine(dir, "nope")], missOut, missErr));

            // Single .cs file with inline <code>...</code> and single .md file with compile_fail (no IDs) + compile error
            string csFile = Path.Combine(dir, "Inline.cs");
            File.WriteAllText(csFile, """
                /// <summary>Demo</summary>
                /// <example><code>var x = 1 + 1;</code></example>
                public static class InlineDoc { }
                """);

            using var csOut = new StringWriter();
            using var csErr = new StringWriter();
            Assert.Equal(0, FerrousCli.Run(["doctest", csFile], csOut, csErr));

            string mdFile = Path.Combine(dir, "Snippets.md");
            File.WriteAllText(mdFile, """
                ```cs compile_fail
                int x = "not an int";
                ```

                ```csharp
                int broken = "oops";
                ```
                """);

            using var mdOut = new StringWriter();
            using var mdErr = new StringWriter();
            Assert.Equal(1, FerrousCli.Run(["doctest", mdFile], mdOut, mdErr));
            Assert.Contains("1 passed, 1 failed", mdErr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DocCommand_CoversInterfacesPropertiesConstructorsAndMissingPath()
    {
        string srcDir = Path.Combine(Path.GetTempPath(), $"ferrous-doc-iface-{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"ferrous-doc-iface-out-{Guid.NewGuid():N}");
        Directory.CreateDirectory(srcDir);
        try
        {
            File.WriteAllText(Path.Combine(srcDir, "Api.cs"), """
                /// <summary>Global interface with <c>inline</c> code and <see cref="IClock"/>.</summary>
                /// <remarks>Implementations should be thread-safe.</remarks>
                public interface IClock
                {
                    /// <summary>Current tick.</summary>
                    /// <value>Monotonic timestamp in ticks.</value>
                    long Now { get; }

                    /// <summary>Advances clock by <paramref name="delta"/>.</summary>
                    /// <param name="delta">Ticks to advance.</param>
                    /// <returns>The updated tick count.</returns>
                    /// <exception cref="System.ArgumentOutOfRangeException">Thrown when <paramref name="delta"/> is negative.</exception>
                    /// <example><code>clock.Tick(1);</code></example>
                    long Tick(long delta);
                }

                /// <summary>Generic box holding <typeparamref name="T"/>.</summary>
                /// <typeparam name="T">Contained value type.</typeparam>
                public sealed record Box<T>(T Value) : IClock
                {
                    /// <summary>Default diagnostic ID.</summary>
                    public const string Id = "FE9999";

                    /// <summary>Creates a box.</summary>
                    public Box() : this(default!) { }

                    /// <inheritdoc />
                    public long Now => 0;

                    /// <inheritdoc />
                    public long Tick(long delta) => delta;
                }
                """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            Assert.Equal(0, FerrousCli.Run(["doc", srcDir, "--output", outDir], stdout, stderr));
            Assert.True(File.Exists(Path.Combine(outDir, "IClock.html")));
            Assert.True(File.Exists(Path.Combine(outDir, "Box_T_.html")));

            string clockHtml = File.ReadAllText(Path.Combine(outDir, "IClock.html"));
            Assert.Contains("ArgumentOutOfRangeException", clockHtml, StringComparison.Ordinal);
            Assert.Contains("Exceptions", clockHtml, StringComparison.Ordinal);
            Assert.Contains("Parameters", clockHtml, StringComparison.Ordinal);
            Assert.Contains("Returns:", clockHtml, StringComparison.Ordinal);
            Assert.Contains("Remarks:", clockHtml, StringComparison.Ordinal);
            Assert.Contains("href=\"IClock.html\"", clockHtml, StringComparison.Ordinal);
            Assert.Contains("tok-kw", clockHtml, StringComparison.Ordinal);
            Assert.Contains("tok-num", clockHtml, StringComparison.Ordinal);
            Assert.Contains("Tick", clockHtml, StringComparison.Ordinal);

            string boxHtml = File.ReadAllText(Path.Combine(outDir, "Box_T_.html"));
            Assert.Contains("Type Parameters", boxHtml, StringComparison.Ordinal);
            Assert.Contains("FE9999", boxHtml, StringComparison.Ordinal);
            Assert.Contains("Monotonic timestamp in ticks.", boxHtml, StringComparison.Ordinal);

            using var missOut = new StringWriter();
            using var missErr = new StringWriter();
            Assert.Equal(1, FerrousCli.Run(["doc", Path.Combine(srcDir, "missing")], missOut, missErr));
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
            if (Directory.Exists(outDir))
            {
                Directory.Delete(outDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TestCommand_FailingDocTestReturnsNonZero()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ferrous-testcmd-fail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Fail.md"), """
                ```csharp
                int x = "bad";
                ```
                """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            Assert.Equal(1, FerrousCli.Run(["test", dir, "--no-dotnet-test"], stdout, stderr));

            // Also cover dotnet test invocation path (--no-doctest on empty temp dir)
            using var stdout2 = new StringWriter();
            using var stderr2 = new StringWriter();
            Assert.Equal(1, FerrousCli.Run(["test", dir, "--no-doctest"], stdout2, stderr2));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
