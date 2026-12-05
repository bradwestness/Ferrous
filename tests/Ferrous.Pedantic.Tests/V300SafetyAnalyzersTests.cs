using Ferrous.Testing;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class V300SafetyAnalyzersTests
{
    [Fact]
    public void FormatString_StringFormat_MismatchesReportFE0443_ValidIsClean()
    {
        const string bad = """
            using System;
            public static class Demo
            {
                public static string BadOutOfRange() => [|string.Format("{0} {2}", "a", "b")|];
                public static string BadHole() => string.Format([|"{0} {2}"|], "a", "b", "c");
                public static string BadUnused() => [|string.Format("{0}", "a", "b")|];
                public static string BadBrace() => string.Format([|"{0} {"|], "a");
                public static string Good() => string.Format("{{literal}} {0} {1:F2}", "a", 3.14);
            }
            """;

        CompileAssert.VerifySpans(bad, FerrousDiagnostics.FormatStringMismatch);
    }

    [Fact]
    public void FormatString_ILogger_PlaceholderMismatchReportsFE0443()
    {
        const string code = """
            namespace Microsoft.Extensions.Logging
            {
                public interface ILogger { }
                public static class LoggerExtensions
                {
                    public static void LogInformation(this ILogger logger, string? message, params object?[] args) { }
                }
            }

            namespace App
            {
                using Microsoft.Extensions.Logging;
                public static class Demo
                {
                    public static void Run(ILogger logger)
                    {
                        [|logger.LogInformation("Order {OrderId} for {UserId}", 42)|];
                        logger.LogInformation("Order {OrderId} for {UserId}", 42, "alice");
                        logger.LogInformation("Escaped {{braces}} {Id}", 1);
                    }
                }
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.FormatStringMismatch);
    }

    [Fact]
    public void CultureInvariance_ParseAndToString_WithoutFormatProviderReportsFE0444()
    {
        const string code = """
            using System;
            using System.Globalization;
            public static class Demo
            {
                public static int BadParse(string s) => [|int.Parse(s)|];
                public static bool BadTryParse(string s, out decimal d) => [|decimal.TryParse(s, out d)|];
                public static string BadToString(decimal d) => [|d.ToString("F2")|];
                public static DateTime BadDate(string s) => [|DateTime.Parse(s)|];

                public static int GoodParse(string s) => int.Parse(s, CultureInfo.InvariantCulture);
                public static string GoodToString(decimal d) => d.ToString("F2", CultureInfo.InvariantCulture);
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.CultureDependentFormatting);
    }

    [Fact]
    public void TimeDiscipline_AmbientClockReadsReportFE0445_TimeProviderIsClean()
    {
        const string code = """
            using System;
            public static class Demo
            {
                public static DateTime BadNow() => [|DateTime.Now|];
                public static DateTime BadToday() => [|DateTime.Today|];
                public static DateTime BadUtcNow() => [|DateTime.UtcNow|];
                public static DateTimeOffset BadOffsetNow() => [|DateTimeOffset.Now|];
                public static DateTimeOffset BadOffsetUtcNow() => [|DateTimeOffset.UtcNow|];
                public static DateTimeOffset Good(TimeProvider timeProvider) => timeProvider.GetUtcNow();
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.AmbientClockAccess);
    }

    [Fact]
    public void AotJsonSerialization_ReflectionOverloadsReportFE0446_TypeInfoIsClean()
    {
        const string code = """
            using System.Text.Json;
            using System.Text.Json.Serialization.Metadata;
            public record Item(int Id);
            public static class Demo
            {
                public static string BadSerialize(Item item) => [|JsonSerializer.Serialize(item)|];
                public static Item? BadDeserialize(string json) => [|JsonSerializer.Deserialize<Item>(json)|];
                public static string GoodSerialize(Item item, JsonTypeInfo<Item> info) => JsonSerializer.Serialize(item, info);
                public static Item? GoodDeserialize(string json, JsonTypeInfo<Item> info) => JsonSerializer.Deserialize(json, info);
            }
            """;

        var aotOptions = new CompileAssertOptions
        {
            GlobalAnalyzerConfigOptions = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty
                .Add("build_property.IsAotCompatible", "true"),
        };

        CompileAssert.VerifySpans(code, FerrousDiagnostics.ReflectionJsonSerialization, aotOptions);
    }

    [Fact]
    public void Interprocedural_ArrayPoolHandoff_SatisfiesReturnAndCatchesPostCallUaf()
    {
        const string code = """
            using System.Buffers;
            public static class Demo
            {
                private static void ReleaseBuffer(byte[] buffer) => ArrayPool<byte>.Shared.Return(buffer);

                public static void CleanHandoff()
                {
                    byte[] buf = ArrayPool<byte>.Shared.Rent(64);
                    buf[0] = 1;
                    ReleaseBuffer(buf);
                }

                public static byte BadUseAfterHelperReturn()
                {
                    byte[] buf = ArrayPool<byte>.Shared.Rent(64);
                    ReleaseBuffer(buf);
                    return [|buf|][0];
                }
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.ArrayPoolLifecycleViolation);
    }

    [Fact]
    public void Interprocedural_ResourceLeak_HelperDisposingParameterPreventsFalsePositive()
    {
        const string code = """
            using System.IO;
            public static class Demo
            {
                private static void ConsumeAndClose(MemoryStream s) => s.Dispose();
                private static int InspectOnly(MemoryStream s) => (int)s.Length;

                public static void CleanHandoff()
                {
                    var s = new MemoryStream();
                    ConsumeAndClose(s);
                }

                public static int LeakedAfterInspect()
                {
                    var [|s = new MemoryStream()|];
                    return InspectOnly(s);
                }
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.ResourceLeak);
    }

    [Fact]
    public void Interprocedural_ImmutablePassedToMutatingHelper_ReportsFE0418()
    {
        const string code = """
            using System.Collections.Generic;
            using Ferrous;
            public static class Demo
            {
                private static void Mutate(List<int> items) => items.Add(99);
                private static int ReadOnly(List<int> items) => items.Count;

                public static int Run([Immutable] List<int> data)
                {
                    Mutate([|data|]);
                    return ReadOnly(data);
                }
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.ImmutableMutation);
    }

    [Fact]
    public void FormatString_AdditionalEdgeCases_CoversZeroPlaceholdersParamsAndLoggerBraces()
    {
        const string code = """
            using System;
            using System.Globalization;
            namespace Microsoft.Extensions.Logging
            {
                public interface ILogger { }
                public static class LoggerExtensions
                {
                    public static void LogWarning(this ILogger logger, string? message, params object?[] args) { }
                }
            }
            namespace App
            {
                using Microsoft.Extensions.Logging;
                public static class Demo
                {
                    public static string NoPlaceholderExtraArg() => [|string.Format("plain text", 1)|];
                    public static string UnmatchedClose() => string.Format([|"bad } brace"|], 1);
                    public static string InvalidIndex() => string.Format([|"{abc}"|], 1);
                    public static string WithProviderGood() => string.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3}", 1, 2, 3, 4);
                    public static void LogErrors(ILogger log)
                    {
                        log.LogWarning([|"Unclosed {Id"|], 1);
                        log.LogWarning([|"Empty {}"|], 1);
                        log.LogWarning([|"Unmatched } brace"|], 1);
                        log.LogWarning("Literal }} ok {Id}", 1);
                    }
                }
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.FormatStringMismatch);
    }

    [Fact]
    public void Interprocedural_AdditionalEdgeCases_CoversUsingBlockLocalFuncAndDoubleReturn()
    {
        const string code = """
            using System.Buffers;
            using System.IO;
            public sealed class Box { public int Value; public int Prop { get; set; } }
            public static class Demo
            {
                private static void DisposeViaUsing(MemoryStream s) { using (s) { _ = s.Length; } }
                private static void ReturnBuf(byte[] b) => ArrayPool<byte>.Shared.Return(b);
                private static void MutateField(Box b) => b.Value = 1;
                private static void MutateProp(Box b) => b.Prop = 2;
                private static void IncrementField(Box b) => b.Value++;

                public static void CleanUsingHelper()
                {
                    var s = new MemoryStream();
                    DisposeViaUsing(s);
                }

                public static void DoubleReturnViaHelper()
                {
                    byte[] buf = ArrayPool<byte>.Shared.Rent(16);
                    ReturnBuf(buf);
                    [|ReturnBuf(buf)|];
                }

                public static void MutateBoxHelpers([Ferrous.Immutable] Box b)
                {
                    MutateField(b);
                    MutateProp(b);
                    IncrementField(b);
                }
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.ArrayPoolLifecycleViolation);
        CompileAssert.Fails(code, FerrousDiagnostics.ImmutableMutation);
    }

    [Fact]
    public void MemorySafety_And_DivisionSafety_AdditionalBranchCoverage()
    {
        const string code = """
            using System;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            using Ferrous;

            public struct BadLayout { public int A; public int B; }
            public static class Demo
            {
                public static unsafe int BadStackalloc(int n)
                {
                    // SAFETY: test fixture
                    Span<int> s = [|stackalloc int[n]|];
                    return s.Length;
                }

                public static unsafe int GoodStackalloc(int n)
                {
                    if (n <= 0 || n > 64) return 0;
                    // SAFETY: bounded stackalloc
                    Span<int> s = stackalloc int[n];
                    return s.Length;
                }

                [NoThrow]
                public static int DivCases(int a, int b)
                {
                    int safeConst = a / 2;
                    int safeGuarded = b != 0 ? a / b : 0;
                    int safeMod = b > 0 ? a % b : 0;
                    return safeConst + safeGuarded + safeMod + (a / b);
                }
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.UnsafeStackOrPinnedMemory, new CompileAssertOptions { AllowUnsafe = true });
        CompileAssert.Fails(code, new CompileAssertOptions { AllowUnsafe = true }, FerrousDiagnostics.UnguardedDivisionByZero);
    }

    [Fact]
    public void MemorySafety_FixedEscape_LoopStackalloc_AndTransmuteCast_Coverage()
    {
        const string code = """
            using System;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;

            public struct UnspecifiedLayout { public int A; public int B; }
            public sealed class RefBox { public int X; }

            public static class Demo
            {
                public static unsafe int* EscapeFixed(int[] arr)
                {
                    // SAFETY: test fixture
                    fixed (int* p = arr)
                    {
                        return p;
                    }
                }

                public static unsafe int StackallocInLoop()
                {
                    int sum = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        // SAFETY: test fixture
                        Span<int> buf = stackalloc int[8];
                        sum += buf[0];
                    }
                    return sum;
                }

                public static unsafe void BadTransmute(RefBox box, Span<UnspecifiedLayout> span)
                {
                    // SAFETY: test fixture
                    _ = Unsafe.As<RefBox, int>(ref box);
                    // SAFETY: test fixture
                    _ = MemoryMarshal.Cast<UnspecifiedLayout, byte>(span);
                }
            }
            """;

        CompileAssert.Fails(code, new CompileAssertOptions { AllowUnsafe = true }, FerrousDiagnostics.UnsafeStackOrPinnedMemory, FerrousDiagnostics.UnsafeMemoryTransmute);
    }

    [Fact]
    public void DivisionSafety_MoreGuardsAndZeroConstant_Coverage()
    {
        const string code = """
            using Ferrous;
            using Ferrous.Results;

            public static class DivDemo
            {
                [Checked]
                public static int Cases(int a, int b, NonZero<int> nz)
                {
                    if (b == 0) return 0;
                    int ok1 = a / b;
                    int ok2 = a / nz.Value;
                    return ok1 + ok2;
                }

                public static Result<int, string> BadMod(int a, int b)
                {
                    if (b < 0) return Result.Ok<int, string>(a % b);
                    return Result.Ok<int, string>(a % b);
                }
            }
            """;

        CompileAssert.Fails(code, FerrousDiagnostics.UnguardedDivisionByZero);
    }

    [Fact]
    public void OwnedDisposableField_And_IndexingSafety_And_AotJsonContext_Coverage()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Text.Json;
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using Ferrous;

            public sealed class LeakingOwner
            {
                private readonly MemoryStream _stream = new();
                public long Length => _stream.Length;
            }

            public sealed class PartialDisposeOwner : IDisposable
            {
                private readonly MemoryStream _s1 = new();
                private readonly MemoryStream _s2 = new();
                public void Dispose() => _s1.Dispose();
            }

            public sealed class AsyncDisposeOwner : IAsyncDisposable
            {
                private readonly MemoryStream _s = new();
                public ValueTask DisposeAsync() => _s.DisposeAsync();
            }

            public static class IndexingAndJsonDemo
            {
                [NoThrow]
                public static int IndexCases(int[] arr, List<int> list, ReadOnlySpan<int> span, string s, int i)
                {
                    int total = 0;
                    for (int k = 0; k < arr.Length; k++) total += arr[k];
                    if ((uint)i < (uint)arr.Length) total += arr[i];
                    if (i >= 0 && i < list.Count) total += list[i];
                    if (i >= 0 && i < span.Length) total += span[i];
                    if (i >= 0 && i < s.Length) total += s[i];
                    return total + arr[i] + span.Slice(i).Length;
                }

                public static string WithContext(int x, JsonSerializerContext ctx) => JsonSerializer.Serialize(x, typeof(int), ctx);
            }
            """;

        CompileAssert.Fails(code, FerrousDiagnostics.OwnedDisposableFieldNotDisposed, FerrousDiagnostics.UncheckedIndexing);
    }

    [Fact]
    public async Task WildcardMatchArm_WhenEnabled_FlagsSwitchExpressionAndStatement()
    {
        const string code = """
            public enum Mode { A, B, C }
            public static class Demo
            {
                public static int Expr(Mode m) => m switch
                {
                    Mode.A => 1,
                    _ => 0,
                };

                public static int Stmt(Mode m)
                {
                    switch (m)
                    {
                        case Mode.A: return 1;
                        default: return 0;
                    }
                }
            }
            """;

        Microsoft.CodeAnalysis.SyntaxTree tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(code);
        var refs = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => (Microsoft.CodeAnalysis.MetadataReference)Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(a.Location))
            .ToList();

        var options = new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
            Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary,
            specificDiagnosticOptions: new Dictionary<string, Microsoft.CodeAnalysis.ReportDiagnostic>
            {
                [FerrousDiagnostics.WildcardMatchArm] = Microsoft.CodeAnalysis.ReportDiagnostic.Warn,
            });

        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("WildcardCov", [tree], refs, options);
        var withAnalyzers = Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzerExtensions.WithAnalyzers(
            compilation,
            [new WildcardMatchArmAnalyzer()]);

        var diags = await withAnalyzers.GetAnalyzerDiagnosticsAsync();
        Assert.Equal(2, diags.Count(d => d.Id == FerrousDiagnostics.WildcardMatchArm));
    }

    [Fact]
    public void UnmanagedMemory_AdditionalAllocatorsAndFreeBranches_Coverage()
    {
        const string code = """
            using System;
            using System.Runtime.InteropServices;

            public static class UnmanagedDemo
            {
                public static unsafe void AllocZeroedAndCoTaskMem(object obj)
                {
                    // SAFETY: test fixture
                    void* p1 = NativeMemory.AllocZeroed(16);
                    NativeMemory.Free(p1);
                    NativeMemory.Free(p1);

                    // SAFETY: test fixture
                    nint h = Marshal.AllocCoTaskMem(16);
                    Marshal.FreeCoTaskMem(h);

                    // SAFETY: test fixture
                    GCHandle gch = GCHandle.Alloc(obj);
                    gch.Free();
                    gch.Free();
                }
            }
            """;

        CompileAssert.Fails(code, new CompileAssertOptions { AllowUnsafe = true }, FerrousDiagnostics.UnmanagedMemorySafety);
    }
}
