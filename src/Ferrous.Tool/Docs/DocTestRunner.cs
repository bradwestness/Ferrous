using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Ferrous.Guard;
using Ferrous.Results;
using Ferrous.Testing;
using Ferrous.Unions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace Ferrous.Tool.Docs;

internal sealed class DocTestOutcome
{
    public DocTestOutcome(DocTestSnippet snippet, bool passed, bool skipped, string? error)
    {
        Snippet = snippet;
        Passed = passed;
        Skipped = skipped;
        Error = error;
    }

    public DocTestSnippet Snippet { get; }

    public bool Passed { get; }

    public bool Skipped { get; }

    public string? Error { get; }
}

internal static class DocTestRunner
{
    private const string DefaultUsings = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        using Ferrous;
        using Ferrous.Guard;
        using Ferrous.Results;
        using Ferrous.Concurrency;
        using Ferrous.Testing;
        """;

    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    [RequiresUnreferencedCode("Executes compiled doc-test assemblies via reflection.")]
    public static DocTestOutcome Execute(DocTestSnippet snippet)
    {
        if (snippet.Mode == DocTestMode.Ignore)
        {
            return new DocTestOutcome(snippet, passed: true, skipped: true, error: null);
        }

        (string source, bool hasEntryPoint) = PrepareSource(snippet.Code);

        try
        {
            if (snippet.Mode == DocTestMode.CompileFail)
            {
                CompileAssert.Fails(source, snippet.ExpectedDiagnosticIds);
                return new DocTestOutcome(snippet, passed: true, skipped: false, error: null);
            }

            if (snippet.Mode == DocTestMode.NoRun || !hasEntryPoint)
            {
                CompileAssert.Succeeds(source);
                return new DocTestOutcome(snippet, passed: true, skipped: false, error: null);
            }

            CompileAssert.Succeeds(source);
            return EmitAndRun(snippet, source);
        }
        catch (FerrousAssertionException ex)
        {
            return new DocTestOutcome(snippet, passed: false, skipped: false, error: ex.Message);
        }
        catch (TargetInvocationException ex)
        {
            Exception inner = ex.InnerException ?? ex;
            return new DocTestOutcome(snippet, passed: false, skipped: false, error: $"{inner.GetType().Name}: {inner.Message}");
        }
    }

    internal static (string Source, bool HasEntryPoint) PrepareSource(string code)
    {
        if (IsFullCompilationUnit(code))
        {
            bool hasUsings = code.Contains("using Ferrous", StringComparison.Ordinal);
            string full = hasUsings ? code : DefaultUsings + "\n\n" + code;
            return (full, HasEntryPoint: false);
        }

        var usings = new StringBuilder(DefaultUsings).AppendLine();
        var body = new StringBuilder();
        foreach (string line in code.Split('\n'))
        {
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith("using ", StringComparison.Ordinal) && trimmed.EndsWith(';'))
            {
                usings.AppendLine(line.TrimEnd());
            }
            else
            {
                body.Append("        ").AppendLine(line.TrimEnd());
            }
        }

        string wrapped = $$"""
            {{usings}}
            public static class __FerrousDocTest
            {
                public static void Run()
                {
            {{body}}
                }
            }
            """;

        return (wrapped, HasEntryPoint: true);
    }

    private static bool IsFullCompilationUnit(string code)
    {
        foreach (string rawLine in code.Split('\n'))
        {
            string line = rawLine.TrimStart();
            if (line.StartsWith("namespace ", StringComparison.Ordinal)
                || line.StartsWith("public class ", StringComparison.Ordinal)
                || line.StartsWith("public sealed class ", StringComparison.Ordinal)
                || line.StartsWith("public static class ", StringComparison.Ordinal)
                || line.StartsWith("public struct ", StringComparison.Ordinal)
                || line.StartsWith("public readonly ", StringComparison.Ordinal)
                || line.StartsWith("public partial ", StringComparison.Ordinal)
                || line.StartsWith("public record ", StringComparison.Ordinal)
                || line.StartsWith("public abstract ", StringComparison.Ordinal)
                || line.StartsWith("public enum ", StringComparison.Ordinal)
                || line.StartsWith("public interface ", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    [RequiresUnreferencedCode("Loads and invokes compiled doc-test assembly.")]
    private static DocTestOutcome EmitAndRun(DocTestSnippet snippet, string source)
    {
        using var peStream = new MemoryStream();
        string? emitErrors = CompileToPeStream(source, peStream);
        if (emitErrors is not null)
        {
            return new DocTestOutcome(snippet, passed: false, skipped: false, error: emitErrors);
        }

        peStream.Position = 0;
        InvokeLoadedAssembly(peStream);
        return new DocTestOutcome(snippet, passed: true, skipped: false, error: null);
    }

    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    private static string? CompileToPeStream(string source, MemoryStream peStream)
    {
        Compilation updated = RunGenerators(CreateCompilation(source));
        EmitResult emitResult = updated.Emit(peStream);
        if (emitResult.Success)
        {
            return null;
        }

        return string.Join("\n", emitResult.Diagnostics
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .Select(static d => d.GetMessage(CultureInfo.InvariantCulture)));
    }

    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    private static CSharpCompilation CreateCompilation(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, path: "DocTest.cs");
        return CSharpCompilation.Create(
            assemblyName: $"FerrousDocTest_{Guid.NewGuid():N}",
            syntaxTrees: [tree],
            references: BuildReferences(),
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
    }

    private static Compilation RunGenerators(CSharpCompilation compilation)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new DiscriminatedUnionGenerator(),
            new NewtypeGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation updated, out _);
        return updated;
    }

    [RequiresUnreferencedCode("Loads and invokes compiled doc-test assembly.")]
    private static void InvokeLoadedAssembly(MemoryStream peStream)
    {
        var loadContext = new CollectibleDocTestContext();
        try
        {
            Assembly asm = loadContext.LoadFromStream(peStream);
            Type? hostType = asm.GetType("__FerrousDocTest");
            MethodInfo? runMethod = hostType?.GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
            runMethod?.Invoke(null, null);
        }
        finally
        {
            loadContext.Unload();
        }
    }

    [RequiresAssemblyFiles("Calls System.Reflection.Assembly.Location")]
    private static MetadataReference[] BuildReferences()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refs = new List<MetadataReference>();

        static void AddIfPresent(string location, HashSet<string> seenSet, List<MetadataReference> list)
        {
            if (!string.IsNullOrEmpty(location) && seenSet.Add(location))
            {
                list.Add(MetadataReference.CreateFromFile(location));
            }
        }

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!asm.IsDynamic)
            {
                AddIfPresent(asm.Location, seen, refs);
            }
        }

        AddIfPresent(typeof(MustUseAttribute).Assembly.Location, seen, refs);
        AddIfPresent(typeof(ScopeGuard).Assembly.Location, seen, refs);
        AddIfPresent(typeof(Result).Assembly.Location, seen, refs);
        AddIfPresent(typeof(CompileAssert).Assembly.Location, seen, refs);
        AddIfPresent(typeof(JsonSerializer).Assembly.Location, seen, refs);

        return [.. refs];
    }

    private sealed class CollectibleDocTestContext : AssemblyLoadContext
    {
        public CollectibleDocTestContext()
            : base(isCollectible: true)
        {
        }
    }
}
