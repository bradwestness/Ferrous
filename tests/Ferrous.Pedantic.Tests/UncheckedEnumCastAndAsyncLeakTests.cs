using System.Globalization;
using Ferrous.Testing;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class UncheckedEnumCastAndAsyncLeakTests
{
    [Fact]
    public void ResourceLeakAnalyzer_TracksIAsyncDisposable_ReportsFE0419()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;

            public sealed class AsyncHandle : IAsyncDisposable
            {
                private readonly System.IO.MemoryStream _stream = new();
                public ValueTask DisposeAsync() => _stream.DisposeAsync();
            }

            public static class Demo
            {
                public static void LeakedAsyncHandle()
                {
                    var handle = new AsyncHandle();
                    _ = handle.GetHashCode();
                }

                public static async Task ProperlyAwaitedUsing()
                {
                    await using var handle = new AsyncHandle();
                    _ = handle.GetHashCode();
                }

                public static async Task ExplicitlyDisposedAsync()
                {
                    var handle = new AsyncHandle();
                    await handle.DisposeAsync();
                }
            }
            """;

        CompileResult result = CompileAssert.Fails(code, ResourceLeakAnalyzer.ResourceLeakDiagnosticId);

        Diagnostic[] fe0419 = result.Diagnostics.Where(static d => d.Id == ResourceLeakAnalyzer.ResourceLeakDiagnosticId).ToArray();
        Assert.Single(fe0419);
        Assert.Contains("handle", fe0419[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void UncheckedEnumCastAnalyzer_FlagsNonConstantNonFlagsCast_AllowsGuardedAndFlags()
    {
        const string code = """
            using System;

            public enum Color { Red = 1, Green = 2, Blue = 3 }

            [Flags]
            public enum Perms { None = 0, Read = 1, Write = 2 }

            public static class Demo
            {
                public static Color BadCast(int raw) => (Color)raw;

                public static Color SafeConstant() => (Color)1;

                public static Perms SafeFlags(int bits) => (Perms)bits;

                public static Color SafeIfGuarded(int raw)
                {
                    if (Enum.IsDefined(typeof(Color), raw))
                    {
                        return (Color)raw;
                    }

                    return Color.Red;
                }

                public static Color SafeEarlyReturnGuarded(int raw)
                {
                    if (!Enum.IsDefined(typeof(Color), raw))
                    {
                        return Color.Red;
                    }

                    return (Color)raw;
                }
            }
            """;

        CompileResult result = CompileAssert.Fails(code, UncheckedEnumCastAnalyzer.DiagnosticId);

        Diagnostic[] fe0429 = result.Diagnostics.Where(static d => d.Id == UncheckedEnumCastAnalyzer.DiagnosticId).ToArray();
        Assert.Single(fe0429);
        string msg = fe0429[0].GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("Color", msg, StringComparison.Ordinal);
        Assert.Contains("Enum.IsDefined", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void CompileAssert_IncludesFE0204_FE0429_AndFE0504()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Runtime.InteropServices;
            using System.Threading;
            using System.Threading.Tasks;

            public enum Status { Open = 1, Closed = 2 }

            public static class IntegrationDemo
            {
                public static int BadSpan()
                {
                    var list = new List<int> { 1 };
                    Span<int> s = CollectionsMarshal.AsSpan(list);
                    list.Add(2);
                    return s[0];
                }

                public static Status BadEnum(int x) => (Status)x;

                public static Task BadLifetime()
                {
                    using var cts = new CancellationTokenSource();
                    return Task.Delay(5, cts.Token);
                }
            }
            """;

        CompileAssert.Fails(code, FerrousDiagnostics.CollectionMutatedWhileBorrowed, FerrousDiagnostics.UncheckedEnumCast, FerrousDiagnostics.DisposedBeforeAwait);
    }
}
