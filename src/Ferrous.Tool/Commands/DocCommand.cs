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
        bool openBrowser = args.Contains("--open", StringComparer.OrdinalIgnoreCase);

        Result<List<string>, string> filesResult = CliHelpers.CollectCSharpFiles(path);
        if (!filesResult.TryGetOk(out List<string>? files))
        {
            return Result.Err<string, string>(filesResult.Match(static _ => string.Empty, static e => e));
        }

        ApiDocModel model = ApiDocExtractor.Extract(title, files, path);
        int count = ApiDocRenderer.RenderSite(model, outputDir);
        string indexPath = Path.Combine(outputDir, "index.html");

        string openNote = string.Empty;
        if (openBrowser && !TryOpenInBrowser(indexPath, out string? openError))
        {
            openNote = $" (could not open browser: {openError})";
        }

        return Result.Ok<string, string>(
            $"Generated static API docs for {count} public type(s) at '{outputDir}' ({indexPath}).{openNote}");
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
