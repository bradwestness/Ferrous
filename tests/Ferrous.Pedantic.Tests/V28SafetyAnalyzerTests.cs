using Ferrous.Concurrency.Analyzers;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Pedantic.Tests;

/// <summary>
/// Exact-span (<c>[|...|]</c>) tests for v2.8 analyzers: <c>FE0507</c> (<c>ValueTask</c> UB),
/// <c>FE0508</c> (uncancellable async loops), and <c>FE0442</c> (unmanaged memory &amp; <c>GCHandle</c> lifecycles).
/// </summary>
public sealed class V28SafetyAnalyzerTests
{
    [Fact]
    public void ValueTaskSafety_DoubleAwaitFieldStoreAndBlockingResult_ExactSpans_FE0507()
    {
        const string marked = """
            using System.Threading.Tasks;

            public sealed class Holder
            {
                private ValueTask<int> [|_stored|];

                public async Task<int> BadDoubleAwait(ValueTask<int> vt)
                {
                    int first = await vt;
                    int second = [|await vt|];
                    return first + second;
                }

                public int BadSyncResult(ValueTask<int> vt) => [|vt.Result|];

                public int SafeGuardedResult(ValueTask<int> vt)
                    => vt.IsCompletedSuccessfully ? vt.Result : 0;

                public async Task<int> SafeSingleAwait(ValueTask<int> vt) => await vt;
            }
            """;

        CompileAssert.VerifySpans(marked, ValueTaskSafetyAnalyzer.DiagnosticId);
    }

    [Fact]
    public void UncancellableAsyncLoop_ExactSpan_FE0508()
    {
        const string marked = """
            using System.Threading;
            using System.Threading.Tasks;

            public static class Worker
            {
                public static async Task BadLoop(CancellationToken ct)
                {
                    [|while (true)
                    {
                        await Task.Yield();
                    }|]
                }

                public static async Task GoodLoop(CancellationToken ct)
                {
                    while (!ct.IsCancellationRequested)
                    {
                        await Task.Yield();
                    }
                }

                public static async Task GoodLoopWithThrow(CancellationToken ct)
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        await Task.Yield();
                    }
                }
            }
            """;

        CompileAssert.VerifySpans(marked, UncancellableAsyncLoopAnalyzer.DiagnosticId);
    }

    [Fact]
    public void UnmanagedMemorySafety_LeakDoubleFreeAndUseAfterFree_ExactSpans_FE0442()
    {
        const string marked = """
            using System;
            using System.Runtime.InteropServices;

            public static class NativeDemo
            {
                public static unsafe void BadLeak()
                {
                    void* [|ptr = NativeMemory.Alloc(64)|];
                    _ = ptr == null;
                }

                public static void BadDoubleFreeAndUaf(object target)
                {
                    GCHandle h = GCHandle.Alloc(target);
                    h.Free();
                    [|h.Free()|];
                    _ = [|h|].IsAllocated;
                }

                public static void SafeMarshal()
                {
                    nint mem = Marshal.AllocHGlobal(64);
                    try
                    {
                        _ = mem != 0;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(mem);
                    }
                }
            }
            """;

        CompileAssert.VerifySpans(
            marked,
            UnmanagedMemorySafetyAnalyzer.DiagnosticId,
            new CompileAssertOptions { AllowUnsafe = true });
    }
}
