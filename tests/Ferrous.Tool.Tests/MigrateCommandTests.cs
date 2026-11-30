using Ferrous.Tool;
using Xunit;

namespace Ferrous.Tool.Tests;

public sealed class MigrateCommandTests
{
    [Fact]
    public void MigrateReportFindsOpportunitiesAndApplyFixesAsyncVoid()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ferrous-migrate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "Legacy.cs");
            File.WriteAllText(
                file,
                """
                using System;
                using System.Threading.Tasks;

                namespace Legacy;

                public sealed class Worker
                {
                    private static int _counter;
                    private readonly object _gate = new();

                    public async void RunAsync()
                    {
                        int x = Task.FromResult(1).Result;
                        int y = Task.FromResult(2).GetAwaiter().GetResult();
                        await Task.Yield();
                        _ = x + y;
                    }

                    public async void OnClick(object sender, EventArgs e)
                    {
                        await Task.Yield();
                    }

                    public string? Find(int id)
                    {
                        lock (_gate)
                        {
                            if (id < 0)
                            {
                                throw new ArgumentException("bad");
                            }

                            _counter++;
                            return null;
                        }
                    }
                }
                """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int reportExit = FerrousCli.Run(["migrate", dir, "--report"], stdout, stderr);

            Assert.Equal(0, reportExit);
            string report = stdout.ToString();
            Assert.Contains("[async-void]", report, StringComparison.Ordinal);
            Assert.Contains("[nullable-return]", report, StringComparison.Ordinal);
            Assert.Contains("[throwing-method]", report, StringComparison.Ordinal);
            Assert.Contains("[raw-lock]", report, StringComparison.Ordinal);
            Assert.Contains("[mutable-static]", report, StringComparison.Ordinal);
            Assert.Contains("[sync-over-async]", report, StringComparison.Ordinal);

            using var applyOut = new StringWriter();
            using var applyErr = new StringWriter();
            int applyExit = FerrousCli.Run(["migrate", dir, "--apply"], applyOut, applyErr);
            Assert.Equal(0, applyExit);
            Assert.Contains("Applied safe mechanical upgrades to 1 file(s)", applyOut.ToString(), StringComparison.Ordinal);

            string updated = File.ReadAllText(file);
            Assert.Contains("public async Task RunAsync()", updated, StringComparison.Ordinal);
            Assert.Contains("int x = await Task.FromResult(1);", updated, StringComparison.Ordinal);
            Assert.Contains("int y = await Task.FromResult(2);", updated, StringComparison.Ordinal);
            Assert.Contains("public async void OnClick(object sender, EventArgs e)", updated, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MigrateReportsCleanCodebaseAndRejectsUnknownFlags()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ferrous-migrate-clean-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(
                Path.Combine(dir, "Clean.cs"),
                """
                namespace Clean;

                public sealed class Good
                {
                    public int Add(int a, int b) => a + b;
                }
                """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = FerrousCli.Run(["migrate", dir], stdout, stderr);
            Assert.Equal(0, exit);
            Assert.Contains("No migration opportunities found", stdout.ToString(), StringComparison.Ordinal);

            using var errOut = new StringWriter();
            using var errErr = new StringWriter();
            int badExit = FerrousCli.Run(["migrate", "--bogus"], errOut, errErr);
            Assert.Equal(1, badExit);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
