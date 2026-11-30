using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Ferrous.Results;
using Ferrous.Unions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Tool;

/// <summary>
/// Entry point and command dispatcher for the <c>dotnet fe</c> CLI tool.
/// </summary>
public static class FerrousCli
{
    private const string EditorConfigMarker = "# Ferrous diagnostics";

    /// <summary>
    /// Executes the <c>dotnet fe</c> CLI with the provided arguments and output writers.
    /// </summary>
    /// <param name="args">Command-line arguments.</param>
    /// <param name="stdout">Standard output writer.</param>
    /// <param name="stderr">Standard error writer.</param>
    /// <returns>Process exit code (<c>0</c> on success, non-zero on error).</returns>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(stdout);
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        Result<string, string> result = command switch
        {
            "expand" => RunExpand(rest),
            "graph" => RunGraph(rest),
            "init" => RunInit(rest),
            "audit" => RunAudit(rest),
            _ => Result.Err<string, string>($"Unknown command '{args[0]}'. Run 'dotnet fe --help' for usage."),
        };

        return result.Match(
            onOk: output =>
            {
                if (!string.IsNullOrEmpty(output))
                {
                    stdout.WriteLine(output);
                }

                return 0;
            },
            onErr: error =>
            {
                stderr.WriteLine($"error: {error}");
                return 1;
            });
    }

    private static void PrintUsage(TextWriter stdout)
    {
        stdout.WriteLine("dotnet fe — Rust-inspired CLI tooling for .NET (Ferrous)");
        stdout.WriteLine();
        stdout.WriteLine("Usage:");
        stdout.WriteLine("  dotnet fe expand <path> [--type <Name>]                       Expand [DiscriminatedUnion] / [Newtype] generated C#");
        stdout.WriteLine("  dotnet fe graph <path> [--format mermaid|text] [--write <f>]  Visualize [Typestate] state machine (or update Markdown)");
        stdout.WriteLine("  dotnet fe init [dir] [--strict]                               Configure .editorconfig for FE* diagnostics");
        stdout.WriteLine("  dotnet fe audit [dir] [--packages] [--allow-licenses <SPDX>]  Audit build hygiene, pinned packages, and SPDX licenses");
    }

    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    private static Result<string, string> RunExpand(string[] args)
    {
        if (args.Length == 0)
        {
            return Result.Err<string, string>("Missing <path> argument. Usage: dotnet fe expand <path> [--type <Name>]");
        }

        string path = args[0];
        string? typeFilter = GetOptionValue(args, "--type");

        Result<List<string>, string> filesResult = CollectCSharpFiles(path);
        if (!filesResult.TryGetOk(out List<string>? files))
        {
            return Result.Err<string, string>(filesResult.Match(static _ => string.Empty, static e => e));
        }

        SyntaxTree[] trees = [.. files.Select(static f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f))];
        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(static a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(DiscriminatedUnionAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(JsonSerializer).Assembly.Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "FerrousExpandTemp",
            syntaxTrees: trees,
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new DiscriminatedUnionGenerator(),
            new NewtypeGenerator());
        driver = driver.RunGenerators(compilation);
        GeneratorDriverRunResult runResult = driver.GetRunResult();

        var sb = new StringBuilder();
        int count = 0;

        foreach (SyntaxTree genTree in runResult.GeneratedTrees)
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
                ? "No [DiscriminatedUnion] declarations found."
                : $"No generated union matching '--type {typeFilter}' found.");
        }

        return Result.Ok<string, string>(sb.ToString().TrimEnd());
    }

    private static Result<string, string> RunGraph(string[] args)
    {
        if (args.Length == 0)
        {
            return Result.Err<string, string>("Missing <path> argument. Usage: dotnet fe graph <path> [--format mermaid|text]");
        }

        string path = args[0];
        string format = (GetOptionValue(args, "--format") ?? "mermaid").ToLowerInvariant();
        string? writePath = GetOptionValue(args, "--write");
        if (format is not ("mermaid" or "text"))
        {
            return Result.Err<string, string>($"Unsupported format '{format}'. Expected 'mermaid' or 'text'.");
        }

        Result<List<string>, string> filesResult = CollectCSharpFiles(path);
        if (!filesResult.TryGetOk(out List<string>? files))
        {
            return Result.Err<string, string>(filesResult.Match(static _ => string.Empty, static e => e));
        }

        var states = new Dictionary<string, (bool IsInitial, bool IsTerminal)>(StringComparer.Ordinal);
        var edges = new List<(string From, string To, string Label)>();

        foreach (string file in files)
        {
            SyntaxTree tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file);
            SyntaxNode root = tree.GetRoot();

            foreach (TypeDeclarationSyntax typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (!TryGetTypestateAttribute(typeDecl, out bool isInitial, out bool isTerminal))
                {
                    continue;
                }

                string stateName = typeDecl.Identifier.ValueText;
                states[stateName] = (isInitial, isTerminal);

                foreach (MethodDeclarationSyntax method in typeDecl.Members.OfType<MethodDeclarationSyntax>())
                {
                    if (!HasAttributeNamed(method.AttributeLists, "ConsumesSelf"))
                    {
                        continue;
                    }

                    string target = method.ReturnType.ToString();
                    edges.Add((stateName, target, $"{method.Identifier.ValueText}()"));
                }
            }
        }

        if (states.Count == 0)
        {
            return Result.Err<string, string>("No [Typestate] declarations found.");
        }

        var incoming = new HashSet<string>(edges.Select(static e => e.To), StringComparer.Ordinal);
        var outgoing = new HashSet<string>(edges.Select(static e => e.From), StringComparer.Ordinal);
        List<string> unreachable = [.. states.Where(kv => !kv.Value.IsInitial && !incoming.Contains(kv.Key)).Select(static kv => kv.Key)];
        List<string> deadEnds = [.. states.Where(kv => !kv.Value.IsTerminal && !outgoing.Contains(kv.Key)).Select(static kv => kv.Key)];

        var sb = new StringBuilder();
        if (format == "mermaid")
        {
            sb.AppendLine("stateDiagram-v2");
            foreach (KeyValuePair<string, (bool IsInitial, bool IsTerminal)> state in states.Where(static kv => kv.Value.IsInitial))
            {
                sb.Append("    [*] --> ").AppendLine(state.Key);
            }

            foreach ((string from, string to, string label) in edges)
            {
                sb.Append("    ").Append(from).Append(" --> ").Append(to).Append(" : ").AppendLine(label);
            }

            foreach (KeyValuePair<string, (bool IsInitial, bool IsTerminal)> state in states.Where(static kv => kv.Value.IsTerminal))
            {
                sb.Append("    ").Append(state.Key).AppendLine(" --> [*]");
            }
        }
        else
        {
            sb.AppendLine("Typestate Graph:");
            foreach (KeyValuePair<string, (bool IsInitial, bool IsTerminal)> state in states)
            {
                string tag = (state.Value.IsInitial, state.Value.IsTerminal) switch
                {
                    (true, true) => " [initial, terminal]",
                    (true, false) => " [initial]",
                    (false, true) => " [terminal]",
                    _ => string.Empty,
                };
                sb.Append("  - ").Append(state.Key).AppendLine(tag);
            }

            foreach ((string from, string to, string label) in edges)
            {
                sb.Append("  ").Append(from).Append(" --(").Append(label).Append(")--> ").AppendLine(to);
            }
        }

        string diagramOnly = sb.ToString().TrimEnd();

        if (writePath is not null && format == "mermaid")
        {
            WriteEmbeddedMermaidGraph(writePath, diagramOnly);
        }

        if (unreachable.Count > 0)
        {
            sb.AppendLine();
            sb.Append("warning: unreachable non-initial typestate(s): ").Append(string.Join(", ", unreachable));
        }

        if (deadEnds.Count > 0)
        {
            sb.AppendLine();
            sb.Append("warning: non-terminal dead-end typestate(s): ").Append(string.Join(", ", deadEnds));
        }

        return Result.Ok<string, string>(sb.ToString().TrimEnd());
    }

    private static Result<string, string> RunInit(string[] args)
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
        block.Append("dotnet_diagnostic.FE0001.severity = ").AppendLine(warnSeverity);
        block.AppendLine("dotnet_diagnostic.FE0100.severity = error");
        block.AppendLine("dotnet_diagnostic.FE0200.severity = error");
        block.AppendLine("dotnet_diagnostic.FE0201.severity = error");
        block.AppendLine("dotnet_diagnostic.FE0202.severity = error");
        block.AppendLine("dotnet_diagnostic.FE0203.severity = error");
        block.AppendLine("dotnet_diagnostic.FE0300.severity = error");
        block.Append("dotnet_diagnostic.FE0301.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0302.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0303.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0400.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0401.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0402.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0403.severity = ").AppendLine(warnSeverity);
        block.AppendLine("dotnet_diagnostic.FE0404.severity = error");
        block.Append("dotnet_diagnostic.FE0405.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0406.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0407.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0408.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0409.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0410.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0411.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0412.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0413.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0414.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0415.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0416.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0417.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0418.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0419.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0500.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0501.severity = ").AppendLine(warnSeverity);
        block.Append("dotnet_diagnostic.FE0502.severity = ").AppendLine(warnSeverity);

        File.AppendAllText(editorConfigPath, block.ToString());

        string mode = strict ? "strict (warnings as errors)" : "default";
        return Result.Ok<string, string>($"Configured Ferrous ({mode}) in '{editorConfigPath}'.\nNext: dotnet add package Ferrous");
    }

    private static Result<string, string> RunAudit(string[] args)
    {
        string dir = args.FirstOrDefault(static a => !a.StartsWith('-')) ?? Directory.GetCurrentDirectory();
        if (!Directory.Exists(dir))
        {
            return Result.Err<string, string>($"Directory '{dir}' does not exist.");
        }

        List<string> xmlFiles = [.. Directory.EnumerateFiles(dir, "*.csproj", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(dir, "Directory.Build.props", SearchOption.AllDirectories))
            .Where(static p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                               !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))];

        if (xmlFiles.Count == 0)
        {
            return Result.Err<string, string>($"No .csproj or Directory.Build.props files found under '{dir}'.");
        }

        string combined = string.Join('\n', xmlFiles.Select(File.ReadAllText));
        bool hasNullable = combined.Contains("<Nullable>enable</Nullable>", StringComparison.OrdinalIgnoreCase);
        bool hasTreatWarnings = combined.Contains("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", StringComparison.OrdinalIgnoreCase);
        bool hasAnalysisLevel = combined.Contains("<AnalysisLevel>", StringComparison.OrdinalIgnoreCase);
        bool hasFerrous = combined.Contains("Ferrous", StringComparison.Ordinal);

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Ferrous Audit ({xmlFiles.Count} project/props files scanned):");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasNullable ? "PASS" : "FAIL")}] Nullable reference types enabled (<Nullable>enable</Nullable>)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasTreatWarnings ? "PASS" : "FAIL")}] Warnings treated as errors (<TreatWarningsAsErrors>true</TreatWarningsAsErrors>)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasAnalysisLevel ? "PASS" : "WARN")}] Roslyn AnalysisLevel configured");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  [{(hasFerrous ? "PASS" : "WARN")}] Ferrous package referenced");

        bool checkPackages = args.Any(static a => a.Equals("--packages", StringComparison.OrdinalIgnoreCase));
        string? allowLicensesRaw = GetOptionValue(args, "--allow-licenses");
        bool packageAuditFailed = false;

        if (checkPackages || allowLicensesRaw is not null)
        {
            HashSet<string>? allowedLicenses = allowLicensesRaw is not null
                ? new HashSet<string>(
                    allowLicensesRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    StringComparer.OrdinalIgnoreCase)
                : null;

            List<string> packageFiles = [.. xmlFiles
                .Concat(Directory.EnumerateFiles(dir, "Directory.Packages.props", SearchOption.AllDirectories)
                    .Where(static p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                                       !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))];

            int pkgCount = 0;
            var floating = new List<string>();
            var disallowedLicenses = new List<string>();

            foreach (string file in packageFiles)
            {
                XDocument doc = XDocument.Load(file);
                foreach (XElement elem in doc.Descendants())
                {
                    if (elem.Name.LocalName is "PackageReference" or "PackageVersion")
                    {
                        string? pkgId = elem.Attribute("Include")?.Value;
                        string? pkgVer = elem.Attribute("Version")?.Value;
                        if (string.IsNullOrEmpty(pkgId))
                        {
                            continue;
                        }

                        pkgCount++;
                        if (pkgVer is not null && pkgVer.Contains('*', StringComparison.Ordinal))
                        {
                            floating.Add($"{pkgId} ({pkgVer})");
                        }
                    }
                    else if (allowedLicenses is not null && elem.Name.LocalName == "PackageLicenseExpression")
                    {
                        string lic = elem.Value.Trim();
                        if (!string.IsNullOrEmpty(lic) && !allowedLicenses.Contains(lic))
                        {
                            disallowedLicenses.Add($"{Path.GetFileName(file)}: {lic}");
                        }
                    }
                }
            }

            sb.AppendLine(CultureInfo.InvariantCulture, $"  [PASS] Packages audited ({pkgCount} package references scanned)");
            if (floating.Count > 0)
            {
                packageAuditFailed = true;
                sb.AppendLine(CultureInfo.InvariantCulture, $"  [FAIL] Floating package versions found: {string.Join(", ", floating)}");
            }
            else
            {
                sb.AppendLine("  [PASS] All package versions are pinned (no '*' floating versions)");
            }

            if (allowedLicenses is not null)
            {
                if (disallowedLicenses.Count > 0)
                {
                    packageAuditFailed = true;
                    sb.AppendLine(CultureInfo.InvariantCulture, $"  [FAIL] Disallowed SPDX license(s): {string.Join(", ", disallowedLicenses)}");
                }
                else
                {
                    sb.AppendLine("  [PASS] SPDX license allowlist satisfied");
                }
            }
        }

        if (!hasNullable || !hasTreatWarnings || packageAuditFailed)
        {
            return Result.Err<string, string>(sb.ToString().TrimEnd());
        }

        return Result.Ok<string, string>(sb.ToString().TrimEnd());
    }

    private static void WriteEmbeddedMermaidGraph(string filePath, string mermaidDiagram)
    {
        const string startMarker = "<!-- ferrous:graph:start -->";
        const string endMarker = "<!-- ferrous:graph:end -->";
        string block = $"{startMarker}\n```mermaid\n{mermaidDiagram}\n```\n{endMarker}";

        if (!File.Exists(filePath))
        {
            File.WriteAllText(filePath, block + "\n");
            return;
        }

        string existing = File.ReadAllText(filePath);
        int startIdx = existing.IndexOf(startMarker, StringComparison.Ordinal);
        int endIdx = existing.IndexOf(endMarker, StringComparison.Ordinal);

        if (startIdx >= 0 && endIdx > startIdx)
        {
            string updated = string.Concat(
                existing.AsSpan(0, startIdx),
                block,
                existing.AsSpan(endIdx + endMarker.Length));
            File.WriteAllText(filePath, updated);
        }
        else
        {
            string separator = existing.EndsWith('\n') ? "\n" : "\n\n";
            File.WriteAllText(filePath, existing + separator + block + "\n");
        }
    }

    private static Result<List<string>, string> CollectCSharpFiles(string path)
    {
        if (File.Exists(path))
        {
            return Result.Ok<List<string>, string>([path]);
        }

        if (Directory.Exists(path))
        {
            List<string> files = [.. Directory.EnumerateFiles(path, "*.cs", SearchOption.AllDirectories)
                .Where(static p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                                   !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))];

            return files.Count > 0
                ? Result.Ok<List<string>, string>(files)
                : Result.Err<List<string>, string>($"No .cs files found under '{path}'.");
        }

        return Result.Err<List<string>, string>($"Path '{path}' does not exist.");
    }

    private static string? GetOptionValue(string[] args, string optionName)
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

    private static bool TryGetTypestateAttribute(TypeDeclarationSyntax typeDecl, out bool isInitial, out bool isTerminal)
    {
        foreach (AttributeListSyntax list in typeDecl.AttributeLists)
        {
            foreach (AttributeSyntax attr in list.Attributes)
            {
                string name = attr.Name.ToString();
                if (name is "Typestate" or "TypestateAttribute" or "Ferrous.Typestate" or "Ferrous.TypestateAttribute")
                {
                    isInitial = false;
                    isTerminal = false;
                    if (attr.ArgumentList is not null)
                    {
                        foreach (AttributeArgumentSyntax arg in attr.ArgumentList.Arguments)
                        {
                            if (arg.NameEquals?.Name.Identifier.ValueText == "IsInitial" &&
                                arg.Expression.ToString() == "true")
                            {
                                isInitial = true;
                            }
                            else if (arg.NameEquals?.Name.Identifier.ValueText == "IsTerminal" &&
                                     arg.Expression.ToString() == "true")
                            {
                                isTerminal = true;
                            }
                        }
                    }

                    return true;
                }
            }
        }

        isInitial = false;
        isTerminal = false;
        return false;
    }

    private static bool HasAttributeNamed(SyntaxList<AttributeListSyntax> lists, string shortName)
    {
        foreach (AttributeListSyntax list in lists)
        {
            foreach (AttributeSyntax attr in list.Attributes)
            {
                string name = attr.Name.ToString();
                if (name == shortName ||
                    name == shortName + "Attribute" ||
                    name == "Ferrous." + shortName ||
                    name == "Ferrous." + shortName + "Attribute")
                {
                    return true;
                }
            }
        }

        return false;
    }
}
