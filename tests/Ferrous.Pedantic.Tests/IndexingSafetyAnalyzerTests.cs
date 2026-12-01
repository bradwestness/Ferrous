using Ferrous.Testing;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class IndexingSafetyAnalyzerTests
{
    [Fact]
    public void UncheckedIndexing_InNoThrowOrResultMethod_ReportsFE0420()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using Ferrous;
            using Ferrous.Results;

            public static class Demo
            {
                [NoThrow]
                public static int BadArray(int[] arr, int idx) => arr[idx];

                public static Result<int, string> BadList(List<int> list, int idx) =>
                    Result.Ok<int, string>(list[idx]);

                [NoThrow]
                public static char BadSpan(ReadOnlySpan<char> span) => span[0];
            }
            """;

        CompileResult result = CompileAssert.Fails(code, IndexingSafetyAnalyzer.UncheckedIndexingDiagnosticId);
        Assert.Equal(3, result.Diagnostics.Count(static d => d.Id == FerrousDiagnostics.UncheckedIndexing));
    }

    [Fact]
    public void ProvenInBoundsLoopsAndGuards_DoNotReportFE0420()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using Ferrous;
            using Ferrous.Results;

            public static class SafeDemo
            {
                [NoThrow]
                public static int SumLoop(int[] arr)
                {
                    int total = 0;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        total += arr[i];
                    }

                    return total;
                }

                [NoThrow]
                public static int GuardedIf(List<int> list, int idx)
                {
                    if (idx >= 0 && idx < list.Count)
                    {
                        return list[idx];
                    }

                    return 0;
                }

                [NoThrow]
                public static int EarlyReturnGuard(int[] arr, int idx)
                {
                    if (idx < 0 || idx >= arr.Length)
                    {
                        return -1;
                    }

                    return arr[idx];
                }

                [NoThrow]
                public static int UnsignedCastGuard(int[] arr, int idx)
                {
                    if ((uint)idx < (uint)arr.Length)
                    {
                        return arr[idx];
                    }

                    return 0;
                }

                [NoThrow]
                public static int ConstantZeroGuard(int[] arr)
                {
                    if (arr.Length > 0)
                    {
                        return arr[0];
                    }

                    return 0;
                }

                [NoThrow]
                public static int SafeGetExtension(int[] arr, int idx) =>
                    arr.Get(idx).UnwrapOr(0);

                // Outside [NoThrow] / Result-returning methods, FE0420 does not fire
                public static int NormalMethod(int[] arr, int idx) => arr[idx];
            }
            """;

        CompileResult result = CompileAssert.Succeeds(code);
        Assert.DoesNotContain(result.Diagnostics, static d => d.Id == FerrousDiagnostics.UncheckedIndexing);
    }
}
