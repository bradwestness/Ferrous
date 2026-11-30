using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Ferrous.Results;
using Ferrous.Unions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Ferrous.Tool.Commands;

internal static class ExpandCommand
{
    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    public static Result<string, string> Run(string[] args)
    {
        if (args.Length == 0)
        {
            return Result.Err<string, string>("Missing <path> argument. Usage: dotnet fe expand <path> [--type <Name>]");
        }

        string path = args[0];
        string? typeFilter = CliHelpers.GetOptionValue(args, "--type");

        Result<List<string>, string> filesResult = CliHelpers.CollectCSharpFiles(path);
        if (!filesResult.TryGetOk(out List<string>? files))
        {
            return Result.Err<string, string>(filesResult.Match(static _ => string.Empty, static e => e));
        }

        CSharpCompilation compilation = CreateCompilation(files);
        ImmutableArray<SyntaxTree> generatedTrees = RunGenerators(compilation);
        return FormatGeneratedTrees(generatedTrees, typeFilter);
    }

    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    private static CSharpCompilation CreateCompilation(List<string> files)
    {
        SyntaxTree[] trees = [.. files.Select(static f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f))];
        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(static a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(DiscriminatedUnionAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(JsonSerializer).Assembly.Location),
        ];

        return CSharpCompilation.Create(
            assemblyName: "FerrousExpandTemp",
            syntaxTrees: trees,
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static ImmutableArray<SyntaxTree> RunGenerators(CSharpCompilation compilation)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new DiscriminatedUnionGenerator(),
            new NewtypeGenerator());
        return driver.RunGenerators(compilation).GetRunResult().GeneratedTrees;
    }

    private static Result<string, string> FormatGeneratedTrees(ImmutableArray<SyntaxTree> generatedTrees, string? typeFilter)
    {
        var sb = new StringBuilder();
        int count = 0;

        foreach (SyntaxTree genTree in generatedTrees)
        {
            string fileName = Path.GetFileName(genTree.FilePath);
            if (typeFilter is not null && !fileName.Contains(typeFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (count > 0)
            {
                sb.AppendLine();
            }

            sb.Append("// === ").Append(fileName).AppendLine(" ===");
            sb.AppendLine(genTree.GetText().ToString().TrimEnd());
            count++;
        }

        if (count == 0)
        {
            return Result.Err<string, string>(typeFilter is null
                ? "No [DiscriminatedUnion] or [Newtype] declarations found."
                : $"No generated type matching '--type {typeFilter}' found.");
        }

        return Result.Ok<string, string>(sb.ToString().TrimEnd());
    }
}
