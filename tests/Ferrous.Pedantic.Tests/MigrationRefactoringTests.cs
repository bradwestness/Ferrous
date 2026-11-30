using Ferrous.CodeFixes;
using Ferrous.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class MigrationRefactoringTests
{
    private static async Task<string> ApplyRefactoringAsync(string source, string cursorMarker, string equivalenceKey)
    {
        int offset = source.IndexOf(cursorMarker, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Cursor marker '{cursorMarker}' not found in source.");

        using var workspace = new AdhocWorkspace();
        Project project = workspace.AddProject("TestProject", LanguageNames.CSharp);
        Document document = workspace.AddDocument(project.Id, "Test.cs", SourceText.From(source));

        var actions = new List<CodeAction>();
        var context = new CodeRefactoringContext(
            document,
            new TextSpan(offset, 0),
            action => actions.Add(action),
            CancellationToken.None);

        var provider = new FerrousMigrationRefactoringProvider();
        await provider.ComputeRefactoringsAsync(context);

        CodeAction action = Assert.Single(actions, a => a.EquivalenceKey == equivalenceKey);
        var operations = await action.GetOperationsAsync(CancellationToken.None);
        ApplyChangesOperation apply = Assert.Single(operations.OfType<ApplyChangesOperation>());
        apply.Apply(workspace, CancellationToken.None);

        Document updated = workspace.CurrentSolution.GetDocument(document.Id)!;
        SourceText text = await updated.GetTextAsync();
        return text.ToString();
    }

    [Fact]
    public async Task ConvertsThrowingMethodToResultAndCompiles()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Parser
            {
                public int ParsePositive(string input)
                {
                    if (!int.TryParse(input, out int n) || n <= 0)
                    {
                        throw new ArgumentException("must be positive");
                    }

                    return n;
                }
            }
            """;

        string result = await ApplyRefactoringAsync(source, "ParsePositive", "Ferrous.Migrate.ThrowingToResult");

        Assert.Contains("using Ferrous.Results;", result, StringComparison.Ordinal);
        Assert.Contains("Result<int, string> ParsePositive", result, StringComparison.Ordinal);
        Assert.Contains("return Result.Err<int, string>(\"must be positive\");", result, StringComparison.Ordinal);
        Assert.Contains("return Result.Ok<int, string>(n);", result, StringComparison.Ordinal);
        CompileAssert.Succeeds(result);
    }

    [Fact]
    public async Task ConvertsAsyncThrowingMethodToTaskOfResultAndCompiles()
    {
        const string source = """
            using System;
            using System.Threading.Tasks;

            namespace Demo;

            public sealed class Loader
            {
                public async Task<int> LoadAsync(int id)
                {
                    await Task.Yield();
                    if (id <= 0)
                    {
                        throw new InvalidOperationException("bad id");
                    }

                    return id * 2;
                }
            }
            """;

        string result = await ApplyRefactoringAsync(source, "LoadAsync", "Ferrous.Migrate.ThrowingToResult");

        Assert.Contains("Task<Result<int, string>> LoadAsync", result, StringComparison.Ordinal);
        Assert.Contains("return Result.Err<int, string>(\"bad id\");", result, StringComparison.Ordinal);
        Assert.Contains("return Result.Ok<int, string>(id * 2);", result, StringComparison.Ordinal);
        CompileAssert.Succeeds(result);
    }

    [Fact]
    public async Task ConvertsNullableMethodToOptionAndSkipsNestedLambdaReturns()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Repo
            {
                public string? FindName(int id)
                {
                    Func<int, string> formatter = x =>
                    {
                        return $"User-{x}";
                    };

                    if (id <= 0)
                    {
                        return null;
                    }

                    return formatter(id);
                }
            }
            """;

        string result = await ApplyRefactoringAsync(source, "FindName", "Ferrous.Migrate.NullableToOption");

        Assert.Contains("using Ferrous.Results;", result, StringComparison.Ordinal);
        Assert.Contains("Option<string> FindName", result, StringComparison.Ordinal);
        Assert.Contains("return $\"User-{x}\";", result, StringComparison.Ordinal);
        Assert.Contains("return Option.None<string>();", result, StringComparison.Ordinal);
        Assert.Contains("return Option.Some(formatter(id));", result, StringComparison.Ordinal);
        CompileAssert.Succeeds(result);
    }

    [Fact]
    public async Task ConvertsAsyncAndExpressionBodiedNullableMethodsToOptionAndCompiles()
    {
        const string asyncSource = """
            using System.Threading.Tasks;

            namespace Demo;

            public sealed class AsyncRepo
            {
                public async Task<string?> FetchAsync(int id)
                {
                    await Task.Yield();
                    if (id <= 0)
                    {
                        return null;
                    }

                    return "Alice";
                }
            }
            """;

        string asyncResult = await ApplyRefactoringAsync(asyncSource, "FetchAsync", "Ferrous.Migrate.NullableToOption");
        Assert.Contains("Task<Option<string>> FetchAsync", asyncResult, StringComparison.Ordinal);
        Assert.Contains("return Option.None<string>();", asyncResult, StringComparison.Ordinal);
        Assert.Contains("return Option.Some(\"Alice\");", asyncResult, StringComparison.Ordinal);
        CompileAssert.Succeeds(asyncResult);

        const string exprSource = """
            namespace Demo;

            public sealed class ExprRepo
            {
                public string? Lookup(int id) => id > 0 ? "Found" : null;
            }
            """;

        string exprResult = await ApplyRefactoringAsync(exprSource, "Lookup", "Ferrous.Migrate.NullableToOption");
        Assert.Contains("Option<string> Lookup", exprResult, StringComparison.Ordinal);
        Assert.Contains("Option.FromNullable(id > 0 ? \"Found\" : null)", exprResult, StringComparison.Ordinal);
        CompileAssert.Succeeds(exprResult);
    }

    [Fact]
    public async Task WrapsPrimitiveParameterInNewtypeAndCompiles()
    {
        const string source = """
            namespace Demo;

            public sealed class Orders
            {
                public void Cancel(int orderId)
                {
                }
            }
            """;

        string result = await ApplyRefactoringAsync(source, "orderId", "Ferrous.Migrate.WrapNewtype");

        Assert.Contains("using Ferrous;", result, StringComparison.Ordinal);
        Assert.Contains("[Newtype(typeof(int))]", result, StringComparison.Ordinal);
        Assert.Contains("public readonly partial struct OrderId;", result, StringComparison.Ordinal);
        Assert.Contains("Cancel(OrderId orderId)", result, StringComparison.Ordinal);
        CompileAssert.Succeeds(result);
    }

    private static async Task<string> ApplyStructuralRefactoringAsync(string source, string cursorMarker, string equivalenceKey)
    {
        int offset = source.IndexOf(cursorMarker, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Cursor marker '{cursorMarker}' not found in source.");

        using var workspace = new AdhocWorkspace();
        Project project = workspace.AddProject("TestProject", LanguageNames.CSharp);
        Document document = workspace.AddDocument(project.Id, "Test.cs", SourceText.From(source));

        var actions = new List<CodeAction>();
        var context = new CodeRefactoringContext(
            document,
            new TextSpan(offset, 0),
            action => actions.Add(action),
            CancellationToken.None);

        var provider = new FerrousStructuralMigrationRefactoringProvider();
        await provider.ComputeRefactoringsAsync(context);

        CodeAction action = Assert.Single(actions, a => a.EquivalenceKey == equivalenceKey);
        var operations = await action.GetOperationsAsync(CancellationToken.None);
        ApplyChangesOperation apply = Assert.Single(operations.OfType<ApplyChangesOperation>());
        apply.Apply(workspace, CancellationToken.None);

        Document updated = workspace.CurrentSolution.GetDocument(document.Id)!;
        SourceText text = await updated.GetTextAsync();
        return text.ToString();
    }

    [Fact]
    public async Task ConvertsAbstractRecordHierarchyToDiscriminatedUnionAndCompiles()
    {
        const string source = """
            namespace Demo;

            public abstract record PaymentState;
            public sealed record Pending(decimal Amount) : PaymentState;
            public sealed record Paid(string ReceiptId) : PaymentState;
            public sealed record Cancelled() : PaymentState;
            """;

        string result = await ApplyStructuralRefactoringAsync(
            source,
            "PaymentState",
            "Ferrous.Migrate.RecordHierarchyToUnion");

        Assert.Contains("using Ferrous;", result, StringComparison.Ordinal);
        Assert.Contains("[DiscriminatedUnion]", result, StringComparison.Ordinal);
        Assert.Contains("public readonly partial struct PaymentState", result, StringComparison.Ordinal);
        Assert.Contains("public static partial PaymentState Pending(decimal Amount);", result, StringComparison.Ordinal);
        Assert.Contains("public static partial PaymentState Paid(string ReceiptId);", result, StringComparison.Ordinal);
        Assert.Contains("public static partial PaymentState Cancelled();", result, StringComparison.Ordinal);
        CompileAssert.Succeeds(result);
    }

    [Fact]
    public async Task ConvertsLockAndFieldToMutexAndCompiles()
    {
        const string source = """
            namespace Demo;

            public sealed class Counter
            {
                private readonly object _gate = new();
                private int _count = 0;

                public void Increment()
                {
                    lock (_gate)
                    {
                        _count++;
                    }
                }
            }
            """;

        string result = await ApplyStructuralRefactoringAsync(
            source,
            "lock (_gate)",
            "Ferrous.Migrate.LockToMutex");

        Assert.Contains("using Ferrous.Concurrency;", result, StringComparison.Ordinal);
        Assert.Contains("Mutex<int> _count = new(0);", result, StringComparison.Ordinal);
        Assert.Contains("using (var guard = _count.Lock())", result, StringComparison.Ordinal);
        Assert.Contains("guard.Value++", result, StringComparison.Ordinal);
        CompileAssert.Succeeds(result);
    }
}
