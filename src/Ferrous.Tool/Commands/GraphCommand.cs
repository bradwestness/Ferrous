using System.Text;
using Ferrous.Results;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Tool.Commands;

internal static class GraphCommand
{
    public static Result<string, string> Run(string[] args)
    {
        if (args.Length == 0)
        {
            return Result.Err<string, string>("Missing <path> argument. Usage: dotnet fe graph <path> [--format mermaid|text] [--write <file>]");
        }

        string path = args[0];
        string format = (CliHelpers.GetOptionValue(args, "--format") ?? "mermaid").ToLowerInvariant();
        string? writePath = CliHelpers.GetOptionValue(args, "--write");
        if (format is not ("mermaid" or "text"))
        {
            return Result.Err<string, string>($"Unsupported format '{format}'. Expected 'mermaid' or 'text'.");
        }

        Result<List<string>, string> filesResult = CliHelpers.CollectCSharpFiles(path);
        if (!filesResult.TryGetOk(out List<string>? files))
        {
            return Result.Err<string, string>(filesResult.Match(static _ => string.Empty, static e => e));
        }

        var states = new Dictionary<string, (bool IsInitial, bool IsTerminal)>(StringComparer.Ordinal);
        var edges = new List<(string From, string To, string Label)>();
        CollectGraph(files, states, edges);

        if (states.Count == 0)
        {
            return Result.Err<string, string>("No [Typestate] declarations found.");
        }

        var sb = new StringBuilder();
        RenderGraph(sb, format, states, edges);

        if (writePath is not null && format == "mermaid")
        {
            WriteEmbeddedMermaidGraph(writePath, sb.ToString().TrimEnd());
        }

        AppendWarnings(sb, states, edges);
        return Result.Ok<string, string>(sb.ToString().TrimEnd());
    }

    private static void CollectGraph(
        List<string> files,
        Dictionary<string, (bool IsInitial, bool IsTerminal)> states,
        List<(string From, string To, string Label)> edges)
    {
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
                    if (CliHelpers.HasAttributeNamed(method.AttributeLists, "ConsumesSelf"))
                    {
                        edges.Add((stateName, method.ReturnType.ToString(), $"{method.Identifier.ValueText}()"));
                    }
                }
            }
        }
    }

    private static void RenderGraph(
        StringBuilder sb,
        string format,
        Dictionary<string, (bool IsInitial, bool IsTerminal)> states,
        List<(string From, string To, string Label)> edges)
    {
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

            return;
        }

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

    private static void AppendWarnings(
        StringBuilder sb,
        Dictionary<string, (bool IsInitial, bool IsTerminal)> states,
        List<(string From, string To, string Label)> edges)
    {
        var incoming = new HashSet<string>(edges.Select(static e => e.To), StringComparer.Ordinal);
        var outgoing = new HashSet<string>(edges.Select(static e => e.From), StringComparer.Ordinal);
        List<string> unreachable = [.. states.Where(kv => !kv.Value.IsInitial && !incoming.Contains(kv.Key)).Select(static kv => kv.Key)];
        List<string> deadEnds = [.. states.Where(kv => !kv.Value.IsTerminal && !outgoing.Contains(kv.Key)).Select(static kv => kv.Key)];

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
                            if (arg.NameEquals?.Name.Identifier.ValueText == "IsInitial" && arg.Expression.ToString() == "true")
                            {
                                isInitial = true;
                            }
                            else if (arg.NameEquals?.Name.Identifier.ValueText == "IsTerminal" && arg.Expression.ToString() == "true")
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
}
