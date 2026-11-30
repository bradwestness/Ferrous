using Ferrous.Testing;
using Xunit;

namespace Ferrous.Pedantic.Tests;

/// <summary>
/// Exact-span (<c>[|...|]</c>) and false-positive edge-case tests verifying that new v2.5/v2.6
/// analyzers pinpoint exact spans and stay silent on valid C# idioms.
/// </summary>
public sealed class ExactSpanAndFalsePositiveTests
{
    [Fact]
    public void DivisionSafety_ExactSpans_AndPatternGuardsStayClean()
    {
        const string marked = """
            using Ferrous;

            public static class Demo
            {
                [NoThrow]
                public static int Mixed(int a, int b)
                {
                    int bad = [|a / b|];
                    int safePatternNotZero = b is not 0 ? a / b : 0;
                    int safePatternGtZero = b is > 0 ? a % b : 0;
                    if (b is 0)
                    {
                        return bad + safePatternNotZero + safePatternGtZero;
                    }

                    return a / b;
                }
            }
            """;

        CompileAssert.VerifySpans(marked, DivisionSafetyAnalyzer.DiagnosticId);
    }

    [Fact]
    public void OwnedDisposableField_ExactSpan_InjectedFieldsStayClean()
    {
        const string marked = """
            using System;
            using System.IO;

            public sealed class InjectedService
            {
                private readonly MemoryStream _injected;
                public InjectedService(MemoryStream injected) => _injected = injected;
                public long Len => _injected.Length;
            }

            public sealed class ProperlyDisposedOwner : IDisposable
            {
                private readonly MemoryStream _owned = new();
                public void Dispose() => _owned.Dispose();
            }

            public sealed class LeakyOwner
            {
                private readonly MemoryStream [|_leaked|] = new();
                public long Len => _leaked.Length;
            }
            """;

        CompileAssert.VerifySpans(marked, OwnedDisposableFieldAnalyzer.DiagnosticId);
    }

    [Fact]
    public void EqualityAndHash_ExactSpans_ReadOnlyRecordStructAndExplicitComparerStayClean()
    {
        const string marked = """
            using System;
            using System.Collections.Generic;

            public readonly record struct GoodKey(int Id);
            public struct PlainKey { public int Id; }

            public sealed class KeyHolder
            {
                private readonly int _safe = 1;
                public int Mutable { get; set; }
                public override int GetHashCode() => HashCode.Combine(_safe, [|Mutable|]);
            }
            """;

        CompileAssert.VerifySpans(marked, EqualityAndHashAnalyzer.MutableHashKeyDiagnosticId);
        // Strip only FE0437 marker in a separate clean check:
        const string markedStructKey = """
            using System.Collections.Generic;

            public readonly record struct GoodKey(int Id);
            public struct PlainKey { public int Id; }

            public static class Demo
            {
                public static void Build(IEqualityComparer<PlainKey> comparer)
                {
                    _ = new Dictionary<GoodKey, int>();
                    _ = new Dictionary<PlainKey, int>(comparer);
                    _ = [|new Dictionary<PlainKey, int>()|];
                }
            }
            """;
        CompileAssert.VerifySpans(markedStructKey, EqualityAndHashAnalyzer.StructHashBoxingDiagnosticId);
    }

    [Fact]
    public void UncheckedEnumCast_ExactSpan_FlagsAndConstantsStayClean()
    {
        const string marked = """
            using System;

            public enum Mode { Fast = 1, Safe = 2 }
            [Flags] public enum Bits { None = 0, A = 1, B = 2 }

            public static class Demo
            {
                public static Mode Run(int raw)
                {
                    _ = (Mode)1;
                    _ = (Bits)raw;
                    return [|(Mode)raw|];
                }
            }
            """;

        CompileAssert.VerifySpans(marked, UncheckedEnumCastAnalyzer.DiagnosticId);
    }
}
