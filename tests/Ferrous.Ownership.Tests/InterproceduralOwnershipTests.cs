using Ferrous.Testing;
using Xunit;

namespace Ferrous.Ownership.Tests;

public sealed class InterproceduralOwnershipTests
{
    [Fact]
    public void UnannotatedHelperForwardingToConsumingOrConsumesSelf_ReportsFE0200AtCaller()
    {
        const string code = """
            using Ferrous;

            public sealed class Handle
            {
                public int Id { get; } = 1;

                [ConsumesSelf]
                public void Close() { }
            }

            public static class ForwardingDemo
            {
                private static void Sink([Consuming] Handle h) { }
                private static void ForwardToSink(Handle h) => Sink(h);
                private static void ForwardToClose(Handle h) => h.Close();
                private static int ReadOnlyHelper(Handle h) => h.Id;

                public static void BadForwardSink()
                {
                    var h = new Handle();
                    ForwardToSink(h);
                    _ = h.Id; // FE0200
                }

                public static void BadForwardClose()
                {
                    var h = new Handle();
                    ForwardToClose(h);
                    _ = h.Id; // FE0200
                }

                public static void SafeReadOnly()
                {
                    var h = new Handle();
                    _ = ReadOnlyHelper(h);
                    _ = h.Id; // OK
                }
            }
            """;

        CompileResult result = CompileAssert.Fails(code, FerrousDiagnostics.UseAfterMove);
        Assert.Equal(2, result.Diagnostics.Count(static d => d.Id == FerrousDiagnostics.UseAfterMove));
    }

    [Fact]
    public void MoveInsideTry_UsedInFinally_ReportsFE0200()
    {
        const string code = """
            using Ferrous;

            public static class TryFinallyDemo
            {
                private static void Consume([Consuming] string s) { }

                public static int BadTryFinally()
                {
                    var buf = "payload";
                    try
                    {
                        Consume(buf);
                        return 1;
                    }
                    finally
                    {
                        _ = buf.Length; // FE0200
                    }
                }
            }
            """;

        CompileResult result = CompileAssert.Fails(code, FerrousDiagnostics.UseAfterMove);
        Assert.Contains(result.Diagnostics, static d => d.Id == FerrousDiagnostics.UseAfterMove);
    }
}
