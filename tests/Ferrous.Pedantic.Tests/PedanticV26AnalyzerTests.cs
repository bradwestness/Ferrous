using System.Collections.Immutable;
using Ferrous.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class PedanticV26AnalyzerTests
{
    [Fact]
    public void DeepenedImmutabilityAndInterprocedural_ReportFE0418_AndFE0421()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using Ferrous;
            using Ferrous.Results;

            public struct Counter
            {
                public int Value;
                public void Inc() => Value++;
            }

            public static class Demo
            {
                public static void MutateByRef(ref int x) => x++;

                public static void BadImmutable([Immutable] List<int> items, [Immutable] int n, [Immutable] Counter c)
                {
                    var alias = items;
                    alias.Add(1);
                    MutateByRef(ref n);
                    c.Inc();
                }

                public static int PublicThrowingHelper() => throw new InvalidOperationException();

                public static Result<int, string> Caller() => Result<int, string>.Ok(PublicThrowingHelper());
            }
            """;

        CompileResult result = CompileAssert.Fails(
            code,
            ImmutabilityAnalyzer.ImmutableMutationDiagnosticId,
            InterproceduralContractAnalyzer.ThrowingHelperCallDiagnosticId);

        Assert.Equal(3, result.Diagnostics.Count(static d => d.Id == FerrousDiagnostics.ImmutableMutation));
        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.InterproceduralThrowInNoThrow);
    }

    [Fact]
    public void MemoryAndDivisionSafety_ReportFE0430_FE0431_AndFE0432()
    {
        const string code = """
            using System;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            using Ferrous;
            using Ferrous.Results;

            public struct UnspecifiedLayout { public int A; public int B; }

            public static class Demo
            {
                public static unsafe void BadMemory(int[] arr)
                {
                    // SAFETY: test
                    int* escaped = null;
                    fixed (int* p = arr)
                    {
                        escaped = p;
                    }

                    for (int i = 0; i < 4; i++)
                    {
                        Span<int> buf = stackalloc int[16];
                        _ = buf.Length;
                    }

                    var u = new UnspecifiedLayout();
                    // SAFETY: test
                    _ = Unsafe.As<UnspecifiedLayout, long>(ref u);
                }

                [NoThrow]
                public static int BadDiv(int a, int b) => a / b;

                [NoThrow]
                public static int SafeDiv(int a, int b, NonZero<int> nz)
                {
                    int x = a / nz.Value;
                    return b != 0 ? a / b : x;
                }
            }
            """;

        CompileResult result = CompileAssert.Fails(
            code,
            new CompileAssertOptions { AllowUnsafe = true },
            MemorySafetyAnalyzer.DanglingPointerOrStackallocDiagnosticId,
            MemorySafetyAnalyzer.UnsafeReinterpretationDiagnosticId,
            DivisionSafetyAnalyzer.DiagnosticId);

        Assert.Equal(2, result.Diagnostics.Count(static d => d.Id == FerrousDiagnostics.UnsafeStackOrPinnedMemory));
        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.UnsafeMemoryTransmute);
        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.UnguardedDivisionByZero);
    }

    [Fact]
    public void EqualityOwnedDisposableAndRecursion_ReportFE0433_FE0434_FE0436_AndFE0437()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.IO;

            public struct NonEquatableKey { public int Id; }

            public sealed class MutableKey
            {
                public int Value { get; set; }
                public override int GetHashCode() => Value.GetHashCode();
            }

            public sealed class LeakyOwner
            {
                private readonly MemoryStream _stream = new();
                public int Size => (int)_stream.Length;
            }

            public sealed class InfiniteLoop
            {
                public int BrokenProp => BrokenProp;
                public int SafeFib(int n) => n <= 1 ? n : SafeFib(n - 1);
            }

            public static class Demo
            {
                public static object UseBoxedKey() => new Dictionary<NonEquatableKey, int>();
            }
            """;

        CompileResult result = CompileAssert.Fails(
            code,
            EqualityAndHashAnalyzer.MutableHashKeyDiagnosticId,
            OwnedDisposableFieldAnalyzer.DiagnosticId,
            UnconditionalRecursionAnalyzer.DiagnosticId,
            EqualityAndHashAnalyzer.StructHashBoxingDiagnosticId);

        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.MutableHashCodeKey);
        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.OwnedDisposableFieldNotDisposed);
        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.UnconditionalRecursion);
        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.NonEquatableStructHashKey);
    }

    [Fact]
    public void OwnedDisposableField_ExemptsSemaphoreSlimWithoutWaitHandle_AndFollowsDisposeHelpers()
    {
        const string okCode = """
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class AsyncGate
            {
                private readonly SemaphoreSlim _sem = new(1, 1);

                public async Task RunAsync()
                {
                    await _sem.WaitAsync();
                    _sem.Release();
                }
            }

            public sealed class HelperDisposer : IDisposable
            {
                private readonly MemoryStream _stream = new();

                public void Dispose()
                {
                    this.CleanupResources();
                }

                private void CleanupResources()
                {
                    _stream.Dispose();
                }
            }
            """;

        CompileAssert.Succeeds(okCode);

        const string waitHandleCode = """
            using System.Threading;

            public sealed class WaitHandleOwner
            {
                private readonly SemaphoreSlim _sem = new(1, 1);

                public WaitHandle GetHandle() => _sem.AvailableWaitHandle;
            }
            """;

        CompileResult result = CompileAssert.Fails(waitHandleCode, OwnedDisposableFieldAnalyzer.DiagnosticId);
        Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.OwnedDisposableFieldNotDisposed);
    }

    [Fact]
    public void OwnedDisposableField_DistinguishesTimerlessCancellationTokenSource_AndFollowsExplicitInterfaceDispose()
    {
        const string okCode = """
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class ShutdownSignal
            {
                private readonly CancellationTokenSource _shutdown = new();

                public CancellationToken Token => _shutdown.Token;

                public void Stop() => _shutdown.Cancel();
            }

            public sealed class ExplicitAsyncDisposer : IAsyncDisposable
            {
                private readonly MemoryStream _stream = new();
                private readonly CancellationTokenSource _poll = new();

                ValueTask IAsyncDisposable.DisposeAsync() => DropAll();

                private ValueTask DropAll()
                {
                    _poll.Cancel();
                    _stream.Dispose();
                    return default;
                }
            }
            """;

        CompileAssert.Succeeds(okCode);

        const string timerCtorCode = """
            using System;
            using System.Threading;

            public sealed class TimerCtsOwner
            {
                private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(5));
                public CancellationToken Token => _cts.Token;
            }
            """;
        Assert.Single(
            CompileAssert.Fails(timerCtorCode, OwnedDisposableFieldAnalyzer.DiagnosticId).Diagnostics,
            static d => d.Id == FerrousDiagnostics.OwnedDisposableFieldNotDisposed);

        const string cancelAfterCode = """
            using System.Threading;

            public sealed class CancelAfterOwner
            {
                private readonly CancellationTokenSource _cts = new();
                public void Arm() => _cts.CancelAfter(1000);
            }
            """;
        Assert.Single(
            CompileAssert.Fails(cancelAfterCode, OwnedDisposableFieldAnalyzer.DiagnosticId).Diagnostics,
            static d => d.Id == FerrousDiagnostics.OwnedDisposableFieldNotDisposed);

        const string linkedCtsCode = """
            using System.Threading;

            public sealed class LinkedCtsOwner
            {
                private readonly CancellationTokenSource _linked;

                public LinkedCtsOwner(CancellationToken parent)
                {
                    _linked = CancellationTokenSource.CreateLinkedTokenSource(parent);
                }

                public CancellationToken Token => _linked.Token;
            }
            """;
        Assert.Single(
            CompileAssert.Fails(linkedCtsCode, OwnedDisposableFieldAnalyzer.DiagnosticId).Diagnostics,
            static d => d.Id == FerrousDiagnostics.OwnedDisposableFieldNotDisposed);

        const string waitHandleCtsCode = """
            using System.Threading;

            public sealed class WaitHandleCtsOwner
            {
                private readonly CancellationTokenSource _cts = new();
                public WaitHandle Handle => _cts.Token.WaitHandle;
            }
            """;
        Assert.Single(
            CompileAssert.Fails(waitHandleCtsCode, OwnedDisposableFieldAnalyzer.DiagnosticId).Diagnostics,
            static d => d.Id == FerrousDiagnostics.OwnedDisposableFieldNotDisposed);

        const string explicitDisposeMissingFieldCode = """
            using System;
            using System.IO;
            using System.Threading.Tasks;

            public sealed class ExplicitDisposeLeak : IAsyncDisposable
            {
                private readonly MemoryStream _stream = new();

                ValueTask IAsyncDisposable.DisposeAsync() => default;
            }
            """;
        Assert.Single(
            CompileAssert.Fails(explicitDisposeMissingFieldCode, OwnedDisposableFieldAnalyzer.DiagnosticId).Diagnostics,
            static d => d.Id == FerrousDiagnostics.OwnedDisposableFieldNotDisposed);
    }

    [Fact]
    public async Task WildcardMatchArmAnalyzer_WhenEnabled_ReportsFE0435()
    {
        const string code = """
            public enum Color { Red, Green, Blue }
            public static class Demo
            {
                public static int Name(Color c) => c switch
                {
                    Color.Red => 1,
                    _ => 0,
                };
            }
            """;

        SyntaxTree tree = CSharpSyntaxTree.ParseText(code);
        var refs = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
            .ToList();

        var options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            specificDiagnosticOptions: ImmutableDictionary<string, ReportDiagnostic>.Empty
                .Add(WildcardMatchArmAnalyzer.DiagnosticId, ReportDiagnostic.Warn));

        CSharpCompilation compilation = CSharpCompilation.Create("WildcardTest", [tree], refs, options);
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new WildcardMatchArmAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();

        Assert.Single(diagnostics, static d => d.Id == WildcardMatchArmAnalyzer.DiagnosticId);
    }

    [Fact]
    public void UnconditionalRecursion_EarlyReturnBaseCase_DoesNotReportFE0436()
    {
        const string code = """
            public static class RecursionCases
            {
                // Valid recursion: early-return base case guards the tail call (Polly / Markdig pattern)
                public static int WithBaseCase(int n)
                {
                    if (n <= 0)
                    {
                        return 0;
                    }

                    return 1 + WithBaseCase(n - 1);
                }

                // Valid property accessor: nameof(Timers) is a compile-time string, not a recursive read (Orleans pattern)
                public static string Timers => GetName(nameof(Timers));

                private static string GetName(string key) => key;

                // Still unconditional: prior 'if' does not exit the method
                public static int WithoutExit(int n)
                {
                    if (n > 0)
                    {
                        _ = n.ToString();
                    }

                    return [|WithoutExit(n - 1)|];
                }
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.UnconditionalRecursion);
    }
}
