using System.Text;
using Ferrous.Results;

namespace Ferrous.Tool.Commands;

internal static class InitCommand
{
    private const string EditorConfigMarker = "# Ferrous Rust-style diagnostics";

    private static readonly string[] ErrorRules =
    [
        "FE0100", "FE0101",
        "FE0200", "FE0201", "FE0202", "FE0203",
        "FE0300",
        "FE0404",
    ];

    private static readonly string[] WarningRules =
    [
        "FE0001",
        "FE0204",
        "FE0301", "FE0302", "FE0303",
        "FE0400", "FE0401", "FE0402", "FE0403",
        "FE0405", "FE0406", "FE0407", "FE0408", "FE0409",
        "FE0410", "FE0411", "FE0412", "FE0413", "FE0414", "FE0415", "FE0416", "FE0417", "FE0418", "FE0419",
        "FE0420", "FE0421", "FE0422", "FE0423", "FE0424", "FE0425", "FE0426", "FE0427", "FE0428", "FE0429",
        "FE0430", "FE0431", "FE0432", "FE0433", "FE0434", "FE0436", "FE0437", "FE0438", "FE0439", "FE0440", "FE0441", "FE0442",
        "FE0500", "FE0501", "FE0502", "FE0503", "FE0504", "FE0505", "FE0506", "FE0507", "FE0508",
    ];

    public static Result<string, string> Run(string[] args)
    {
        bool strict = args.Any(static a => a.Equals("--strict", StringComparison.OrdinalIgnoreCase));
        string dir = args.FirstOrDefault(static a => !a.StartsWith('-')) ?? Directory.GetCurrentDirectory();

        if (!Directory.Exists(dir))
        {
            return Result.Err<string, string>($"Directory '{dir}' does not exist.");
        }

        string editorConfigPath = Path.Combine(dir, ".editorconfig");
        string existing = File.Exists(editorConfigPath) ? File.ReadAllText(editorConfigPath) : string.Empty;

        if (existing.Contains(EditorConfigMarker, StringComparison.Ordinal))
        {
            return Result.Ok<string, string>($".editorconfig at '{editorConfigPath}' already contains Ferrous diagnostic settings.");
        }

        string warnSeverity = strict ? "error" : "warning";
        var block = new StringBuilder();
        if (string.IsNullOrEmpty(existing))
        {
            block.AppendLine("root = true");
            block.AppendLine();
        }
        else if (!existing.EndsWith('\n'))
        {
            block.AppendLine();
        }

        block.AppendLine("[*.cs]");
        block.AppendLine(EditorConfigMarker);
        foreach (string id in ErrorRules)
        {
            block.Append("dotnet_diagnostic.").Append(id).AppendLine(".severity = error");
        }

        foreach (string id in WarningRules)
        {
            block.Append("dotnet_diagnostic.").Append(id).Append(".severity = ").AppendLine(warnSeverity);
        }

        File.AppendAllText(editorConfigPath, block.ToString());

        string mode = strict ? "strict (warnings as errors)" : "default";
        return Result.Ok<string, string>($"Configured Ferrous ({mode}) in '{editorConfigPath}'.\nNext: dotnet add package Ferrous");
    }
}
