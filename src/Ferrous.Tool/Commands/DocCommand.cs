using System.Diagnostics;
using Ferrous.Results;
using Ferrous.Tool.Docs;

namespace Ferrous.Tool.Commands;

internal static class DocCommand
{
    public static Result<string, string> Run(string[] args)
    {
        string path = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal)
            ? args[0]
            : Directory.GetCurrentDirectory();

        string outputDir = CliHelpers.GetOptionValue(args, "--output")
            ?? Path.Combine(Directory.GetCurrentDirectory(), "docs-site");
        string title = CliHelpers.GetOptionValue(args, "--title")
            ?? Path.GetFileName(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string? logoPath = CliHelpers.GetOptionValue(args, "--logo");
        bool openBrowser = args.Contains("--open", StringComparer.OrdinalIgnoreCase);
        bool watch = args.Contains("--watch", StringComparer.OrdinalIgnoreCase);

        if (logoPath is not null && !File.Exists(logoPath))
        {
            return Result.Err<string, string>($"Logo file not found: {logoPath}");
        }

        Result<List<string>, string> filesResult = CliHelpers.CollectCSharpFiles(path);
        if (!filesResult.TryGetOk(out List<string>? files))
        {
            return Result.Err<string, string>(filesResult.Match(static _ => string.Empty, static e => e));
        }

        ApiDocModel model = ApiDocExtractor.Extract(title, files, path);
        int count = ApiDocRenderer.RenderSite(model, outputDir, logoPath);
        string indexPath = Path.Combine(outputDir, "index.html");

        string openNote = string.Empty;
        if (openBrowser && !TryOpenInBrowser(indexPath, out string? openError))
        {
            openNote = $" (could not open browser: {openError})";
        }

        if (watch && Directory.Exists(path))
        {
            WatchAndRebuild(path, title, outputDir, logoPath);
        }

        return Result.Ok<string, string>(
            $"Generated static API docs for {count} public type(s) at '{outputDir}' ({indexPath}).{openNote}");
    }

    private static void WatchAndRebuild(string path, string title, string outputDir, string? logoPath)
    {
        Console.WriteLine($"Watching '{path}' for *.cs changes (press Ctrl+C to stop)...");
        using var stopSignal = new ManualResetEventSlim(false);
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            stopSignal.Set();
        };
        Console.CancelKeyPress += handler;

        using var watcher = new FileSystemWatcher(path, "*.cs")
        {
            IncludeSubdirectories = true,
            EnableRaisingEvents = true,
        };

        FileSystemEventHandler onChanged = (_, e) =>
        {
            if (CliHelpers.IsBuildArtifactPath(e.FullPath))
            {
                return;
            }

            Result<List<string>, string> refreshed = CliHelpers.CollectCSharpFiles(path);
            if (refreshed.TryGetOk(out List<string>? refreshedFiles))
            {
                ApiDocModel updated = ApiDocExtractor.Extract(title, refreshedFiles, path);
                int rebuilt = ApiDocRenderer.RenderSite(updated, outputDir, logoPath);
                Console.WriteLine($"Rebuilt API docs for {rebuilt} public type(s).");
            }
        };

        watcher.Changed += onChanged;
        watcher.Created += onChanged;
        watcher.Deleted += onChanged;

        try
        {
            stopSignal.Wait();
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static bool TryOpenInBrowser(string indexPath, out string? error)
    {
        try
        {
            Process.Start(new ProcessStartInfo(indexPath) { UseShellExecute = true });
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            error = ex.Message;
            return false;
        }
    }
}
