using System.Collections.Immutable;
using System.Globalization;
using Ferrous.Results;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class PedanticSafetyAnalyzerTests
{
    [Fact]
    public async Task ClosedAbstractRecord_NonExhaustiveSwitch_ReportsFE0400()
    {
        const string code = """
            using Ferrous;

            [Closed]
            public abstract record Payment
            {
                public sealed record Card(decimal Amount) : Payment;
                public sealed record Cash(decimal Amount) : Payment;
                public sealed record Crypto(string Tx) : Payment;
            }

            public static class Demo
            {
                public static int BadExpr(Payment p) => p switch
                {
                    Payment.Card => 1,
                    Payment.Cash => 2,
                };

                public static int GoodExpr(Payment p) => p switch
                {
                    Payment.Card => 1,
                    Payment.Cash => 2,
                    Payment.Crypto => 3,
                };

                public static void BadStmt(Payment p)
                {
                    switch (p)
                    {
                        case Payment.Card:
                            break;
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new PedanticAnalyzer());

        Diagnostic[] fe0400 = diagnostics.Where(d => d.Id == PedanticAnalyzer.ExhaustiveEnumDiagnosticId).ToArray();
        Assert.Equal(2, fe0400.Length);
        Assert.Contains("'Crypto'", fe0400[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThrowingBclCallsInNoThrowOrResult_ReportFE0410()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using Ferrous;
            using Ferrous.Results;

            public static class Demo
            {
                public static Result<int, string> ParseAndLookup(string s, int[] arr, Dictionary<string, int> map, int? opt)
                {
                    int a = int.Parse(s);              // FE0410
                    int b = arr.First();               // FE0410
                    int c = Convert.ToInt32(s);        // FE0410
                    int d = map[s];                    // FE0410
                    int e = opt.Value;                 // FE0410
                    return Result.Ok<int, string>(a + b + c + d + e);
                }

                public static int RegularMethod(string s) => int.Parse(s); // OK outside [NoThrow]/Result
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new PedanticSafetyAnalyzer());

        Assert.Equal(5, diagnostics.Count(d => d.Id == PedanticSafetyAnalyzer.ThrowingBclCallDiagnosticId));
    }

    [Fact]
    public async Task EmptyCatchBlock_ReportsFE0411()
    {
        const string code = """
            using System;

            public static class Demo
            {
                public static void Run()
                {
                    try { } catch (Exception) { } // FE0411
                    try { } catch { }             // FE0411
                    try { } catch (Exception) { throw; } // OK
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new PedanticSafetyAnalyzer());

        Assert.Equal(2, diagnostics.Count(d => d.Id == PedanticSafetyAnalyzer.SwallowedExceptionDiagnosticId));
    }

    [Fact]
    public async Task DefensiveStructCopy_ReportsFE0412()
    {
        const string code = """
            public struct MutableCounter
            {
                public int Value;
                public int Increment() => ++Value;
                public int NonReadOnlyProp => Value;
                public readonly int ReadOnlyMethod() => Value;
            }

            public sealed class Holder
            {
                private readonly MutableCounter _counter = new();

                public int Run(in MutableCounter param)
                {
                    int a = _counter.Increment();       // FE0412
                    int b = _counter.NonReadOnlyProp;   // FE0412
                    int c = param.Increment();          // FE0412
                    int d = _counter.ReadOnlyMethod();  // OK
                    return a + b + c + d;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new PedanticSafetyAnalyzer());

        Assert.Equal(3, diagnostics.Count(d => d.Id == PedanticSafetyAnalyzer.DefensiveStructCopyDiagnosticId));
    }

    [Fact]
    public async Task AllocationsInsideNoAlloc_ReportFE0413()
    {
        const string code = """
            using System;
            using Ferrous;

            public static class Demo
            {
                private static void TakesParams(params int[] items) { }

                [NoAlloc]
                public static void Bad(int x)
                {
                    var obj = new object();          // FE0413 (heap new)
                    var arr = new int[4];            // FE0413 (array alloc)
                    object boxed = x;                // FE0413 (boxing)
                    TakesParams(1, 2);               // FE0413 (implicit params array)
                    Func<int> cap = () => x + 1;     // FE0413 (capturing closure)
                    Func<int> ok = static () => 42;  // OK
                    _ = (obj, arr, boxed, cap, ok);
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new PedanticSafetyAnalyzer());

        Diagnostic[] fe0413 = diagnostics.Where(d => d.Id == PedanticSafetyAnalyzer.AllocationInNoAllocDiagnosticId).ToArray();
        Assert.True(
            fe0413.Length == 5,
            $"Expected 5 FE0413 diagnostics, got {fe0413.Length}:\n{string.Join("\n", fe0413.Select(d => d.GetMessage(CultureInfo.InvariantCulture)))}");
    }

    [Fact]
    public async Task UncheckedArithmeticInCheckedScope_ReportsFE0414()
    {
        const string code = """
            using Ferrous;

            public static class Demo
            {
                [Checked]
                public static int Compute(int a, int b)
                {
                    int bad1 = a + b;            // FE0414
                    bad1 *= 2;                   // FE0414
                    int ok = checked(a + b);     // OK
                    return ok;
                }

                public static int UncheckedOutside(int a, int b) => a + b; // OK
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new PedanticSafetyAnalyzer());

        Assert.Equal(2, diagnostics.Count(d => d.Id == PedanticSafetyAnalyzer.UncheckedArithmeticDiagnosticId));
    }

    [Fact]
    public async Task LossyOrSignChangingCasts_ReportFE0415()
    {
        const string code = """
            public static class Demo
            {
                public static void Run(long big, int signed, double dbl)
                {
                    int a = (int)big;          // FE0415 (narrowing)
                    uint b = (uint)signed;     // FE0415 (sign loss)
                    int c = (int)dbl;          // FE0415 (float truncation)
                    int okChecked = checked((int)big); // OK
                    byte okConst = (byte)42;   // OK (constant)
                    _ = (a, b, c, okChecked, okConst);
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new PedanticSafetyAnalyzer());

        Assert.Equal(3, diagnostics.Count(d => d.Id == PedanticSafetyAnalyzer.LossyNumericCastDiagnosticId));
    }

    [Fact]
    public async Task FloatEqualityAndHashKeys_ReportFE0416()
    {
        const string code = """
            using System.Collections.Generic;

            public static class Demo
            {
                public static bool Run(double a, double b)
                {
                    var map = new Dictionary<double, int>(); // FE0416
                    var set = new HashSet<float>();          // FE0416
                    _ = (map, set);
                    return a == b || a != b;                 // FE0416 x2
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new PedanticSafetyAnalyzer());

        Assert.Equal(4, diagnostics.Count(d => d.Id == PedanticSafetyAnalyzer.FloatEqualityOrHashKeyDiagnosticId));
    }

    [Fact]
    public async Task UndocumentedAndOverbroadUnsafe_ReportsFE0417()
    {
        const string code = """
            using System.Runtime.CompilerServices;

            public static class Demo
            {
                public static unsafe void OverbroadMethod() { } // FE0417

                public static void Blocks()
                {
                    unsafe { } // FE0417 (missing SAFETY comment)

                    // SAFETY: trivial empty block with no pointer dereferences
                    unsafe { } // OK

                    int x = 1;
                    _ = Unsafe.As<int, uint>(ref x); // FE0417

                    // SAFETY: int and uint have identical size and alignment
                    _ = Unsafe.As<int, uint>(ref x); // OK
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, new PedanticSafetyAnalyzer(), allowUnsafe: true);

        Assert.Equal(3, diagnostics.Count(d => d.Id == PedanticSafetyAnalyzer.UndocumentedUnsafeDiagnosticId));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source,
        DiagnosticAnalyzer analyzer,
        bool allowUnsafe = false)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(NoAllocAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Result<,>).Assembly.Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "PedanticSafetyTestAssembly",
            syntaxTrees: [tree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([analyzer]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
