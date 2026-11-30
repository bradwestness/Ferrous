using System.Globalization;
using System.Text;
using Ferrous.Results;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Tool.Commands;

/// <summary>
/// Implements <c>dotnet fe migrate [path] [--report | --apply]</c> for progressive C# → Ferrous migration.
/// Scans C# codebases for throwing methods, nullable-returning methods, raw <c>lock</c> blocks,
/// mutable <c>static</c> fields, and <c>async void</c> methods, and optionally applies safe mechanical upgrades.
/// </summary>
public static class MigrateCommand
{
    /// <summary>Executes the <c>migrate</c> subcommand.</summary>
    public static Result<string, string> Run(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string targetPath = ".";
        bool apply = false;

        foreach (string arg in args)
        {
            if (arg is "--apply")
            {
                apply = true;
            }
            else if (arg is "--report")
            {
                apply = false;
            }
            else if (arg.StartsWith('-'))
            {
                return Result.Err<string, string>($"Unknown option '{arg}'. Supported: --report, --apply.");
            }
            else
            {
                targetPath = arg;
            }
        }

        Result<List<string>, string> filesResult = CliHelpers.CollectCSharpFiles(targetPath);
        if (!filesResult.TryGetOk(out List<string>? files))
        {
            return filesResult.TryGetErr(out string? err)
                ? Result.Err<string, string>(err)
                : Result.Err<string, string>("Failed to enumerate C# files.");
        }
        var findings = new List<MigrationFinding>();
        int modifiedFiles = 0;

        foreach (string file in files)
        {
            string source = File.ReadAllText(file);
            SyntaxTree tree = CSharpSyntaxTree.ParseText(source, path: file);
            SyntaxNode root = tree.GetRoot();

            CollectFindings(file, root, findings);

            if (apply)
            {
                string updated = ApplySafeUpgrades(root);
                if (!string.Equals(updated, source, StringComparison.Ordinal))
                {
                    File.WriteAllText(file, updated);
                    modifiedFiles++;
                }
            }
        }

        return Result.Ok<string, string>(FormatReport(targetPath, files.Count, findings, apply, modifiedFiles));
    }

    private static void CollectFindings(string file, SyntaxNode root, List<MigrationFinding> findings)
    {
        foreach (MethodDeclarationSyntax method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            int line = method.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            string name = method.Identifier.ValueText;

            if (IsAsyncVoid(method))
            {
                findings.Add(new MigrationFinding("async-void", file, line, $"{name}: async void -> async Task (auto-fixable with --apply)"));
            }

            if (method.ReturnType is NullableTypeSyntax)
            {
                findings.Add(new MigrationFinding("nullable-return", file, line, $"{name}: returns {method.ReturnType} -> Option<T> (IDE lightbulb available)"));
            }

            if (IsThrowingNonResultMethod(method))
            {
                findings.Add(new MigrationFinding("throwing-method", file, line, $"{name}: throws exception -> Result<T, TError> (IDE lightbulb available)"));
            }
        }

        foreach (LockStatementSyntax lockStmt in root.DescendantNodes().OfType<LockStatementSyntax>())
        {
            int line = lockStmt.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            findings.Add(new MigrationFinding("raw-lock", file, line, "raw lock(...) -> consider Mutex<T> / RwLock<T>"));
        }

        foreach (FieldDeclarationSyntax field in root.DescendantNodes().OfType<FieldDeclarationSyntax>())
        {
            bool isStatic = field.Modifiers.Any(SyntaxKind.StaticKeyword);
            bool isReadOnlyOrConst = field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword)
                || field.Modifiers.Any(SyntaxKind.ConstKeyword);
            if (isStatic && !isReadOnlyOrConst)
            {
                int line = field.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                string fieldName = field.Declaration.Variables.FirstOrDefault()?.Identifier.ValueText ?? "field";
                findings.Add(new MigrationFinding("mutable-static", file, line, $"{fieldName}: mutable static field -> consider Mutex<T> or readonly"));
            }
        }
    }

    private static bool IsAsyncVoid(MethodDeclarationSyntax method)
    {
        return method.Modifiers.Any(SyntaxKind.AsyncKeyword)
            && method.ReturnType is PredefinedTypeSyntax predefined
            && predefined.Keyword.IsKind(SyntaxKind.VoidKeyword);
    }

    private static bool IsEventHandlerSignature(MethodDeclarationSyntax method)
    {
        if (method.ParameterList.Parameters.Count != 2)
        {
            return false;
        }

        string secondType = method.ParameterList.Parameters[1].Type?.ToString() ?? string.Empty;
        return secondType.EndsWith("EventArgs", StringComparison.Ordinal);
    }

    private static bool IsThrowingNonResultMethod(MethodDeclarationSyntax method)
    {
        if (method.Body is null)
        {
            return false;
        }

        string ret = method.ReturnType.ToString();
        if (ret.StartsWith("Result<", StringComparison.Ordinal) || ret.StartsWith("Task<Result<", StringComparison.Ordinal))
        {
            return false;
        }

        return method.Body.DescendantNodes().OfType<ThrowStatementSyntax>().Any();
    }

    private static string ApplySafeUpgrades(SyntaxNode root)
    {
        var rewriter = new SafeMigrationRewriter();
        SyntaxNode updated = rewriter.Visit(root);
        return updated.ToFullString();
    }

    private static string FormatReport(
        string targetPath,
        int fileCount,
        List<MigrationFinding> findings,
        bool applied,
        int modifiedFiles)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Ferrous Migration Report — '{targetPath}' ({fileCount} C# file(s) scanned)");
        sb.AppendLine(new string('-', 64));

        if (findings.Count == 0)
        {
            sb.AppendLine("No migration opportunities found. Codebase is already Ferrous-idiomatic!");
            return sb.ToString().TrimEnd();
        }

        foreach (IGrouping<string, MigrationFinding> group in findings.GroupBy(f => f.Category, StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"[{group.Key}] ({group.Count()})");
            foreach (MigrationFinding item in group.Take(10))
            {
                string fileName = Path.GetFileName(item.File);
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {fileName}:{item.Line} — {item.Description}");
            }

            if (group.Count() > 10)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  ... and {group.Count() - 10} more.");
            }
        }

        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Total opportunities: {findings.Count}");
        if (applied)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Applied safe mechanical upgrades to {modifiedFiles} file(s).");
        }
        else
        {
            sb.AppendLine("Tip: Run 'dotnet fe migrate <path> --apply' for safe mechanical upgrades, or use IDE Ctrl+. refactorings.");
        }

        return sb.ToString().TrimEnd();
    }

    private sealed record MigrationFinding(string Category, string File, int Line, string Description);

    private sealed class SafeMigrationRewriter : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (base.VisitMethodDeclaration(node) is not MethodDeclarationSyntax visited)
            {
                return null;
            }

            if (IsAsyncVoid(visited) && !IsEventHandlerSignature(visited))
            {
                TypeSyntax taskType = SyntaxFactory.ParseTypeName("Task").WithTriviaFrom(visited.ReturnType);
                return visited.WithReturnType(taskType);
            }

            return visited;
        }
    }
}
