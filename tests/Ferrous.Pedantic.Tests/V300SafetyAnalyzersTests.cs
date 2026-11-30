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

        CompileAssert.VerifySpans(bad, "FE0443");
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

        CompileAssert.VerifySpans(code, "FE0443");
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

        CompileAssert.VerifySpans(code, "FE0444");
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

        CompileAssert.VerifySpans(code, "FE0445");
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

        CompileAssert.VerifySpans(code, "FE0446");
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

        CompileAssert.VerifySpans(code, "FE0439");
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

        CompileAssert.VerifySpans(code, "FE0419");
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

        CompileAssert.VerifySpans(code, "FE0418");
    }
}
