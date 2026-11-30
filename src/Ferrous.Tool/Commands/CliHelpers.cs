using Ferrous.Results;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Tool.Commands;

internal static class CliHelpers
{
    public static Result<List<string>, string> CollectCSharpFiles(string path)
    {
        if (File.Exists(path))
        {
            return Result.Ok<List<string>, string>([path]);
        }

        if (Directory.Exists(path))
        {
            List<string> files = [.. Directory.EnumerateFiles(path, "*.cs", SearchOption.AllDirectories)
                .Where(static p => !IsBuildArtifactPath(p))];

            return files.Count > 0
                ? Result.Ok<List<string>, string>(files)
                : Result.Err<List<string>, string>($"No .cs files found under '{path}'.");
        }

        return Result.Err<List<string>, string>($"Path '{path}' does not exist.");
    }

    public static bool IsBuildArtifactPath(string path)
        => path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    public static string? GetOptionValue(string[] args, string optionName)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(optionName, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    public static bool HasAttributeNamed(SyntaxList<AttributeListSyntax> lists, string shortName)
    {
        foreach (AttributeListSyntax list in lists)
        {
            foreach (AttributeSyntax attr in list.Attributes)
            {
                string name = attr.Name.ToString();
                if (name == shortName ||
                    name == shortName + "Attribute" ||
                    name.EndsWith("." + shortName, StringComparison.Ordinal) ||
                    name.EndsWith("." + shortName + "Attribute", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
