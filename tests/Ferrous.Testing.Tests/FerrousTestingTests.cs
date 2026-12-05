using Ferrous.Results;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Testing.Tests;

public sealed class FerrousTestingTests
{
    [Fact]
    public void ResultAssertions_OkAndErr_SucceedAndThrowWithDetails()
    {
        Result<int, string> ok = Result.Ok<int, string>(42);
        Result<int, string> err = Result.Err<int, string>("boom");

        Assert.Equal(42, ok.AssertOk());
        Assert.Equal("boom", err.AssertErr());

        FerrousAssertionException errEx = Assert.Throws<FerrousAssertionException>(() => err.AssertOk("should parse"));
        Assert.Contains("Err(boom)", errEx.Message, StringComparison.Ordinal);
        Assert.Contains("should parse", errEx.Message, StringComparison.Ordinal);

        FerrousAssertionException okEx = Assert.Throws<FerrousAssertionException>(() => ok.AssertErr());
        Assert.Contains("Ok(42)", okEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionAssertions_SomeAndNone_SucceedAndThrowWithDetails()
    {
        Option<string> some = Option.Some("hello");
        Option<string> none = Option.None<string>();

        Assert.Equal("hello", some.AssertSome());
        none.AssertNone();

        FerrousAssertionException noneEx = Assert.Throws<FerrousAssertionException>(() => none.AssertSome("expected greeting"));
        Assert.Contains("None", noneEx.Message, StringComparison.Ordinal);
        Assert.Contains("expected greeting", noneEx.Message, StringComparison.Ordinal);

        FerrousAssertionException someEx = Assert.Throws<FerrousAssertionException>(() => some.AssertNone());
        Assert.Contains("Some(hello)", someEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AllocAssert_ZeroAndAtMost_PassForZeroAllocAndFailForHeapAlloc()
    {
        int sum = AllocAssert.Zero(static () => Result.Ok<int, string>(41).Map(static x => x + 1).UnwrapOr(0));
        Assert.Equal(42, sum);

        AllocAssert.Zero(static () =>
        {
            Option<int> opt = Option.Some(10).Map(static x => x * 2);
            _ = opt.UnwrapOr(0);
        });

        AllocAssert.AtMost(static () => _ = new byte[64], maxBytes: 1024);

        Assert.Throws<FerrousAssertionException>(() =>
            AllocAssert.Zero(static () => _ = new object()));

        Assert.Throws<FerrousAssertionException>(() =>
            AllocAssert.Zero(static () => new object()));
    }

    [Fact]
    public void CompileAssert_Succeeds_PassesForValidUnionAndNewtypeCode()
    {
        const string code = """
            using Ferrous;

            namespace Sample;

            [Newtype(typeof(int))]
            public readonly partial struct OrderId;

            [DiscriminatedUnion]
            public readonly partial struct Outcome
            {
                public static partial Outcome Done(OrderId id);
                public static partial Outcome Empty();
            }

            public static class Runner
            {
                public static int Eval()
                {
                    var o = Outcome.Done(new OrderId(7));
                    return o.Match(id => id.Value, () => 0);
                }
            }
            """;

        CompileResult result = CompileAssert.Succeeds(code, new CompileAssertOptions { TreatWarningsAsErrors = true });
        Assert.True(result.GeneratedSources.Length >= 2);
    }

    [Fact]
    public void CompileAssert_Fails_DetectsFerrousOwnershipTypestateAndNoDefault()
    {
        const string movedCode = """
            using Ferrous;
            public static class Demo
            {
                public static void Take([Consuming] string s) { }
                public static void Run()
                {
                    var buf = "hi";
                    Take(buf);
                    _ = buf.Length;
                }
            }
            """;

        CompileResult res = CompileAssert.Fails(movedCode, FerrousDiagnostics.UseAfterMove);
        Assert.Contains(res.Diagnostics, static d => d.Id == FerrousDiagnostics.UseAfterMove);

        // Also supports unspecified expected IDs (any error or FE* diagnostic)
        CompileAssert.Fails(movedCode);

        const string defaultResultCode = """
            using Ferrous.Results;
            public static class Demo
            {
                public static Result<int, string> Bad() => default;
            }
            """;

        CompileAssert.Fails(defaultResultCode, FerrousDiagnostics.DefaultValueForbidden);
    }

    [Fact]
    public void CompileAssert_ThrowsWhenExpectationsAreViolated()
    {
        Assert.Throws<FerrousAssertionException>(() =>
            CompileAssert.Succeeds("public class Broken { int x = \"oops\"; }"));

        Assert.Throws<FerrousAssertionException>(() =>
            CompileAssert.Fails("public class Clean { public int X => 1; }"));

        Assert.Throws<FerrousAssertionException>(() =>
            CompileAssert.Fails("public class Clean { public int X => 1; }", FerrousDiagnostics.UseAfterMove));
    }

    [Fact]
    public void FerrousAssertionException_ConstructorsWork()
    {
        var e1 = new FerrousAssertionException();
        var e2 = new FerrousAssertionException("msg");
        var inner = new InvalidOperationException("inner");
        var e3 = new FerrousAssertionException("outer", inner);

        Assert.NotNull(e1.Message);
        Assert.Equal("msg", e2.Message);
        Assert.Same(inner, e3.InnerException);
    }

    [Fact]
    public void CompileAssert_VerifySpans_PassesAndReportsMismatchesAndAllowsUnsafe()
    {
        const string validMarked = """
            using System;
            public static class Demo
            {
                public static DateTime Bad() => [|DateTime.Now|];
            }
            """;

        CompileAssert.VerifySpans(validMarked, FerrousDiagnostics.AmbientClockAccess);

        // Count mismatch
        Assert.Throws<FerrousAssertionException>(() =>
            CompileAssert.VerifySpans("using System; public static class Demo { public static DateTime Bad() => DateTime.Now; }", FerrousDiagnostics.AmbientClockAccess));

        // Span mismatch
        Assert.Throws<FerrousAssertionException>(() =>
            CompileAssert.VerifySpans("using System; public static class Demo { public static [|DateTime|] Bad() => DateTime.Now; }", FerrousDiagnostics.AmbientClockAccess));

        // AllowUnsafe option
        const string unsafeCode = """
            public static class UnsafeDemo
            {
                public static unsafe int Read(int* p)
                {
                    // SAFETY: pointer is assumed valid for test
                    return *p;
                }
            }
            """;

        CompileAssert.Succeeds(unsafeCode, new CompileAssertOptions { AllowUnsafe = true });
    }

    [Fact]
    public void FerrousDiagnostics_ContainsUniqueValidConstantsAndWorksWithCompileAssert()
    {
        var fields = typeof(FerrousDiagnostics)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(static f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
            .ToArray();

        Assert.Equal(72, fields.Length);
        var values = fields.Select(static f => (string)f.GetRawConstantValue()!).ToArray();
        Assert.Equal(values.Length, values.Distinct(StringComparer.Ordinal).Count());
        Assert.All(values, static id =>
        {
            Assert.Equal(6, id.Length);
            Assert.StartsWith("FE0", id, StringComparison.Ordinal);
        });

        CompileAssert.VerifySpans(
            "using System; public static class D { public static DateTime Now() => [|DateTime.Now|]; }",
            FerrousDiagnostics.AmbientClockAccess);
    }

    [Fact]
    public void CompileAssert_GlobalAnalyzerConfigOptions_ForwardsBuildPropertiesAndEditorConfigOptions()
    {
        const string code = """
            using System.Text.Json;
            public static class JsonDemo
            {
                public static string Serialize(int x) => [|JsonSerializer.Serialize(x)|];
            }
            """;

        var opts = new CompileAssertOptions
        {
            GlobalAnalyzerConfigOptions = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty
                .Add("build_property.IsAotCompatible", "true"),
        };

        CompileAssert.VerifySpans(code, FerrousDiagnostics.ReflectionJsonSerialization, opts);

        // Verify VerifySpans throws cleanly on count mismatch and span mismatch
        Assert.Throws<FerrousAssertionException>(() =>
            CompileAssert.VerifySpans(
                "public static class Clean { public static int X() => [|1|]; }",
                FerrousDiagnostics.AmbientClockAccess));

        Assert.Throws<FerrousAssertionException>(() =>
            CompileAssert.VerifySpans(
                "using System; public static class D { public static DateTime [|Now() => DateTime.Now|]; }",
                FerrousDiagnostics.AmbientClockAccess));
    }
}
