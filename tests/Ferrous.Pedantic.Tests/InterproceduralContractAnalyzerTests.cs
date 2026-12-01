using Ferrous.Testing;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class InterproceduralContractAnalyzerTests
{
    [Fact]
    public void TransitiveThrowingHelper_InNoThrowOrResultMethod_ReportsFE0421()
    {
        const string code = """
            using System;
            using Ferrous;
            using Ferrous.Results;

            public static class Demo
            {
                private static void ThrowLeaf() => throw new InvalidOperationException("boom");
                private static void MiddleHelper() => ThrowLeaf();
                private static int PureHelper(int x) => x + 1;

                // Recursive helper (must not infinite-loop)
                private static int Factorial(int n) => n <= 1 ? 1 : n * Factorial(n - 1);

                [NoThrow]
                public static int BadNoThrow(int x)
                {
                    MiddleHelper(); // FE0421
                    return PureHelper(x) + Factorial(x);
                }

                public static Result<int, string> BadResult(int x)
                {
                    ThrowLeaf(); // FE0421
                    return Result.Ok<int, string>(PureHelper(x));
                }

                [NoThrow]
                public static int CleanNoThrow(int x) => PureHelper(x) + Factorial(x);
            }
            """;

        CompileResult result = CompileAssert.Fails(code, InterproceduralContractAnalyzer.ThrowingHelperCallDiagnosticId);
        Assert.Equal(2, result.Diagnostics.Count(static d => d.Id == FerrousDiagnostics.InterproceduralThrowInNoThrow));
    }

    [Fact]
    public void TransitiveAllocatingHelper_InNoAllocMethod_ReportsFE0422()
    {
        const string code = """
            using Ferrous;

            public static class AllocDemo
            {
                private static object AllocateObj() => new object();
                private static int[] AllocateArr() => new int[4];
                private static object MiddleAlloc() => AllocateObj();
                private static int ZeroAllocAdd(int a, int b) => a + b;

                [NoAlloc]
                public static int BadHotPath(int x)
                {
                    _ = MiddleAlloc(); // FE0422
                    _ = AllocateArr(); // FE0422
                    return ZeroAllocAdd(x, 1);
                }

                [NoAlloc]
                public static int CleanHotPath(int x) => ZeroAllocAdd(x, 2);
            }
            """;

        CompileResult result = CompileAssert.Fails(code, InterproceduralContractAnalyzer.AllocatingHelperCallDiagnosticId);
        Assert.Equal(2, result.Diagnostics.Count(static d => d.Id == FerrousDiagnostics.InterproceduralAllocInNoAlloc));
    }
}
