using System.Globalization;
using Ferrous.Testing;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class NoAllocAndCallChainTests
{
    [Fact]
    public void NoAlloc_FlagsInterpolationConcatLinqForEachYieldDelegatesAndBcl()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;
            using Ferrous;

            public sealed class CustomRefEnumerable
            {
                public IEnumerator<int> GetEnumerator() => null!;
            }

            public sealed class NoAllocCases
            {
                private int InstanceCompute() => 7;

                [NoAlloc]
                public string BadInterpolation(int x) => $"value={x}";

                [NoAlloc]
                public string BadConcat(string a, string b) => a + b;

                [NoAlloc]
                public string BadCompoundConcat(string a)
                {
                    a += "!";
                    return a;
                }

                [NoAlloc]
                public int BadLinq(int[] data) => data.Where(static x => x > 0).Count();

                [NoAlloc]
                public int BadInterfaceForEach(IEnumerable<int> items)
                {
                    int sum = 0;
                    foreach (int item in items)
                    {
                        sum += item;
                    }

                    return sum;
                }

                [NoAlloc]
                public int BadRefEnumeratorForEach(CustomRefEnumerable items)
                {
                    int sum = 0;
                    foreach (int item in items)
                    {
                        sum += item;
                    }

                    return sum;
                }

                [NoAlloc]
                public IEnumerable<int> BadIterator()
                {
                    yield return 1;
                }

                [NoAlloc]
                public Func<int> BadInstanceMethodGroup() => InstanceCompute;

                [NoAlloc]
                public int[] BadCollectionExpr() => [1, 2, 3];

                [NoAlloc]
                public void BadBclCalls(int x, string text, ReadOnlySpan<int> span, List<int> list)
                {
                    _ = span.ToArray();
                    _ = x.ToString();
                    _ = Task.FromResult(x);
                    _ = text.Split(',');
                    _ = string.Join(",", list);
                }
            }
            """;

        CompileResult result = CompileAssert.Fails(code, FerrousDiagnostics.AllocationInNoAlloc);
        Diagnostic[] fe0413 = result.Diagnostics
            .Where(static d => d.Id == FerrousDiagnostics.AllocationInNoAlloc)
            .ToArray();

        // 1 interpolation + 1 concat + 1 compound concat + 2 LINQ (Where + Count) + 1 interface foreach
        // + 1 ref enumerator foreach + 1 yield + 1 instance method group + 1 collection expr + 5 BCL calls = 15
        Assert.True(
            fe0413.Length >= 14,
            $"Expected at least 14 FE0413 diagnostics, got {fe0413.Length}:\n{string.Join("\n", fe0413.Select(static d => d.GetMessage(CultureInfo.InvariantCulture)))}");

        string allMessages = string.Join("\n", fe0413.Select(static d => d.GetMessage(CultureInfo.InvariantCulture)));
        Assert.Contains("string interpolation", allMessages, StringComparison.Ordinal);
        Assert.Contains("string concatenation", allMessages, StringComparison.Ordinal);
        Assert.Contains("LINQ call", allMessages, StringComparison.Ordinal);
        Assert.Contains("interface foreach", allMessages, StringComparison.Ordinal);
        Assert.Contains("foreach allocating enumerator", allMessages, StringComparison.Ordinal);
        Assert.Contains("iterator state machine", allMessages, StringComparison.Ordinal);
        Assert.Contains("instance method group delegate", allMessages, StringComparison.Ordinal);
        Assert.Contains("collection expression", allMessages, StringComparison.Ordinal);
        Assert.Contains("ToArray()", allMessages, StringComparison.Ordinal);
        Assert.Contains("ToString()", allMessages, StringComparison.Ordinal);
        Assert.Contains("Task.FromResult()", allMessages, StringComparison.Ordinal);
        Assert.Contains("string.Split()", allMessages, StringComparison.Ordinal);
    }

    [Fact]
    public void NoAlloc_AllowsZeroAllocHandlersSpanParamsStructForEachConstantsAndStaticDelegates()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using Ferrous;

            public static class CleanCases
            {
                private const string Prefix = "ok";

                private static int StaticCompute() => 42;

                private static int SumSpan(params ReadOnlySpan<int> values)
                {
                    int total = 0;
                    foreach (int v in values)
                    {
                        total += v;
                    }

                    return total;
                }

                [NoAlloc]
                public static int CleanHotPath(int x, List<int> list, int[] arr, string text, Span<char> dest)
                {
                    // Constant interpolation & constant concat are compile-time constants (0 alloc).
                    string c1 = $"const-{Prefix}";
                    string c2 = Prefix + "-suffix";
                    string c3 = text.ToString();

                    // Interpolated-string handler target (TryWrite) is zero-alloc.
                    _ = dest.TryWrite($"x={x}", out _);

                    // C# 13 params ReadOnlySpan<T> & empty array expression & span collection expression.
                    int s1 = SumSpan(1, 2, 3);
                    ReadOnlySpan<int> inlineSpan = [1, 2, 3];
                    int[] empty = [];

                    // Struct enumerators (List<T>.Enumerator), arrays, spans, and string foreach are zero-alloc.
                    int sum = s1 + empty.Length + c1.Length + c2.Length + c3.Length;
                    foreach (int item in list)
                    {
                        sum += item;
                    }

                    foreach (int item in arr)
                    {
                        sum += item;
                    }

                    foreach (int item in inlineSpan)
                    {
                        sum += item;
                    }

                    foreach (char ch in text)
                    {
                        sum += ch;
                    }

                    Func<int> staticMethodGroup = StaticCompute;
                    Func<int> staticLambda = static () => 1;
                    return sum + staticMethodGroup() + staticLambda();
                }
            }
            """;

        CompileResult result = CompileAssert.Succeeds(code);
        Assert.DoesNotContain(result.Diagnostics, static d => d.Id == FerrousDiagnostics.AllocationInNoAlloc);
    }

    [Fact]
    public void NoAlloc_AsyncMethods_FlagsTaskAndUnpooledValueTask_AllowsPoolingBuilder()
    {
        const string code = """
            using System.Runtime.CompilerServices;
            using System.Threading.Tasks;
            using Ferrous;

            public static class AsyncNoAllocCases
            {
                [NoAlloc]
                public static async Task BadAsyncTask()
                {
                    await Task.CompletedTask;
                }

                [NoAlloc]
                public static async Task<int> BadAsyncTaskOfT()
                {
                    await Task.CompletedTask;
                    return 1;
                }

                [NoAlloc]
                public static async ValueTask BadUnpooledValueTask()
                {
                    await ValueTask.CompletedTask;
                }

                [NoAlloc]
                public static async ValueTask<int> BadUnpooledValueTaskOfT()
                {
                    await ValueTask.CompletedTask;
                    return 1;
                }

                [NoAlloc]
                [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
                public static async ValueTask GoodPooledValueTask()
                {
                    await ValueTask.CompletedTask;
                }

                [NoAlloc]
                [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<int>))]
                public static async ValueTask<int> GoodPooledValueTaskOfT()
                {
                    await ValueTask.CompletedTask;
                    return 42;
                }
            }
            """;

        CompileResult result = CompileAssert.Fails(code, FerrousDiagnostics.AllocationInNoAlloc);
        Diagnostic[] fe0413 = result.Diagnostics
            .Where(static d => d.Id == FerrousDiagnostics.AllocationInNoAlloc)
            .ToArray();

        Assert.Equal(4, fe0413.Length);
        string joined = string.Join("\n", fe0413.Select(static d => d.GetMessage(CultureInfo.InvariantCulture)));
        Assert.Contains("BadAsyncTask", joined, StringComparison.Ordinal);
        Assert.Contains("BadAsyncTaskOfT", joined, StringComparison.Ordinal);
        Assert.Contains("BadUnpooledValueTask", joined, StringComparison.Ordinal);
        Assert.Contains("BadUnpooledValueTaskOfT", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("GoodPooledValueTask", joined, StringComparison.Ordinal);
    }

    [Fact]
    public void InterproceduralContracts_ReportFullCallChainAndAdditionalLeafLocation()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;
            using Ferrous;

            public static class ChainDemo
            {
                private static string FormatKey(int id) => $"key:{id}";
                private static string AppendEntry(int id) => FormatKey(id);

                private static void ThrowLeaf() => throw new InvalidOperationException("boom");
                private static void MidThrow() => ThrowLeaf();

                private static async Task AsyncHelper() => await Task.CompletedTask;

                [NoAlloc]
                public static int Commit(int id)
                {
                    string s = AppendEntry(id);
                    _ = AsyncHelper();
                    return s.Length;
                }

                [NoThrow]
                public static void SafeEntry()
                {
                    MidThrow();
                }
            }
            """;

        CompileResult result = CompileAssert.Fails(
            code,
            FerrousDiagnostics.InterproceduralAllocInNoAlloc,
            FerrousDiagnostics.InterproceduralThrowInNoThrow);

        Diagnostic[] allocDiags = result.Diagnostics
            .Where(static d => d.Id == FerrousDiagnostics.InterproceduralAllocInNoAlloc)
            .ToArray();
        Assert.Equal(2, allocDiags.Length);

        Diagnostic interpDiag = Assert.Single(allocDiags, static d =>
            d.GetMessage(CultureInfo.InvariantCulture).Contains("Commit() -> AppendEntry() -> FormatKey()", StringComparison.Ordinal));
        Assert.Contains("string interpolation", interpDiag.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Single(interpDiag.AdditionalLocations);

        Diagnostic asyncDiag = Assert.Single(allocDiags, static d =>
            d.GetMessage(CultureInfo.InvariantCulture).Contains("Commit() -> AsyncHelper()", StringComparison.Ordinal));
        Assert.Contains("async 'Task' method", asyncDiag.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        Diagnostic throwDiag = Assert.Single(result.Diagnostics, static d =>
            d.Id == FerrousDiagnostics.InterproceduralThrowInNoThrow);
        Assert.Contains("SafeEntry() -> MidThrow() -> ThrowLeaf()", throwDiag.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Single(throwDiag.AdditionalLocations);
    }

    [Fact]
    public void NoAlloc_ExemptsColdThrowPathsConditionalDebugAndDoesNotReturnHelpers_AndDeduplicatesSelfRecursion()
    {
        const string code = """
            using System;
            using System.Diagnostics;
            using System.Diagnostics.CodeAnalysis;
            using Ferrous;

            public static class OssPatterns
            {
                [DoesNotReturn]
                private static void ThrowBounds(int index) =>
                    throw new ArgumentOutOfRangeException(nameof(index), $"index {index} out of bounds");

                private static int ReadInt32(ReadOnlySpan<int> buf, int index)
                {
                    if ((uint)index >= (uint)buf.Length)
                    {
                        ThrowBounds(index);
                    }

                    return buf[index];
                }

                [NoAlloc]
                public static int CleanHotRead(ReadOnlySpan<int> buf, int index)
                {
                    Debug.Assert(index >= 0, "negative index: " + index);
                    if (buf.IsEmpty)
                    {
                        throw new InvalidOperationException($"empty buffer at {index}");
                    }

                    return ReadInt32(buf, index);
                }

                [NoAlloc]
                public static int RecursiveAlloc(int n)
                {
                    _ = new object(); // direct FE0413 only; must NOT also emit redundant FE0422 self-chain
                    return n <= 0 ? 0 : RecursiveAlloc(n - 1);
                }

                [NoAlloc]
                public static Exception NonThrownExceptionAlloc()
                {
                    return new InvalidOperationException("returned not thrown"); // FE0413 still fires!
                }

                [NoThrow]
                public static int StillCaughtByNoThrow(ReadOnlySpan<int> buf, int index)
                {
                    return ReadInt32(buf, index); // FE0421 must STILL catch transitive throw via [DoesNotReturn]
                }
            }
            """;

        CompileResult result = CompileAssert.Fails(
            code,
            FerrousDiagnostics.AllocationInNoAlloc,
            FerrousDiagnostics.InterproceduralThrowInNoThrow);

        Diagnostic[] fe0413 = result.Diagnostics
            .Where(static d => d.Id == FerrousDiagnostics.AllocationInNoAlloc)
            .ToArray();
        Assert.Equal(2, fe0413.Length);
        Assert.DoesNotContain(fe0413, static d => d.GetMessage(CultureInfo.InvariantCulture).Contains("CleanHotRead", StringComparison.Ordinal));

        // Zero FE0422 false positives (neither CleanHotRead -> ReadInt32 -> ThrowBounds nor RecursiveAlloc -> RecursiveAlloc)
        Assert.DoesNotContain(result.Diagnostics, static d => d.Id == FerrousDiagnostics.InterproceduralAllocInNoAlloc);

        // FE0421 still catches StillCaughtByNoThrow -> ReadInt32 -> ThrowBounds
        Diagnostic fe0421 = Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.InterproceduralThrowInNoThrow);
        Assert.Contains("StillCaughtByNoThrow() -> ReadInt32() -> ThrowBounds()", fe0421.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void NoAlloc_FlagsAllNonStringToStringOverloads_IncludingPrimitivesAndFormatProviders()
    {
        const string code = """
            using System;
            using System.Globalization;
            using Ferrous;

            public static class ToStringCases
            {
                [NoAlloc]
                public static void BadToStrings(int x, long y, ReadOnlySpan<char> chars)
                {
                    _ = x.ToString();
                    _ = 42.ToString();
                    _ = x.ToString(CultureInfo.InvariantCulture);
                    _ = x.ToString("X");
                    _ = y.ToString("D", CultureInfo.InvariantCulture);
                    _ = chars.ToString();
                }

                [NoAlloc]
                public static void CleanStringToString(string s)
                {
                    _ = s.ToString();
                    _ = s.ToString(CultureInfo.InvariantCulture);
                }
            }
            """;

        CompileResult result = CompileAssert.Fails(code, FerrousDiagnostics.AllocationInNoAlloc);
        Diagnostic[] fe0413 = result.Diagnostics
            .Where(static d => d.Id == FerrousDiagnostics.AllocationInNoAlloc)
            .ToArray();

        Assert.Equal(6, fe0413.Length);
        Assert.All(fe0413, static d =>
            Assert.Contains("BadToStrings", d.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }
}
