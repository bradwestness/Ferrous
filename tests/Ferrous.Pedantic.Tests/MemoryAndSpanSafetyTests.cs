using Ferrous.Testing;
using Xunit;

namespace Ferrous.Pedantic.Tests;

/// <summary>
/// Exact-span (<c>[|...|]</c>) tests for v2.7 modern .NET memory, <c>Span&lt;T&gt;</c>,
/// <c>Memory&lt;T&gt;</c>, <c>IMemoryOwner&lt;T&gt;</c>, <c>ArrayPool&lt;T&gt;</c>,
/// <c>MemoryMarshal</c>, unbounded <c>stackalloc</c>, and <c>[InlineArray]</c> safety rules.
/// </summary>
public sealed class MemoryAndSpanSafetyTests
{
    [Fact]
    public void MemoryPoolSafety_EscapedMemoryAndPointer_ExactSpans_FE0438()
    {
        const string marked = """
            using System;
            using System.Buffers;

            public static class Demo
            {
                public static Memory<byte> BadReturn()
                {
                    using IMemoryOwner<byte> owner = MemoryPool<byte>.Shared.Rent(64);
                    return [|owner.Memory|];
                }

                public static unsafe void BadOuterAssign(Memory<byte> mem)
                {
                    void* escaped = null;
                    using (MemoryHandle handle = mem.Pin())
                    {
                        [|escaped = handle.Pointer|];
                    }

                    _ = escaped == null;
                }

                public static byte SafeCopy()
                {
                    using IMemoryOwner<byte> owner = MemoryPool<byte>.Shared.Rent(64);
                    return owner.Memory.Span[0];
                }
            }
            """;

        CompileAssert.VerifySpans(
            marked,
            MemoryPoolSafetyAnalyzer.DiagnosticId,
            new CompileAssertOptions { AllowUnsafe = true });
    }

    [Fact]
    public void ArrayPoolSafety_UseAfterReturnDoubleReturnAndUnsliced_ExactSpans_FE0439()
    {
        const string marked = """
            using System;
            using System.Buffers;

            public static class Demo
            {
                public static byte BadLifecycle(int len)
                {
                    byte[] buf = ArrayPool<byte>.Shared.Rent(len);
                    Span<byte> badSlice = [|buf.AsSpan()|];
                    ArrayPool<byte>.Shared.Return(buf);
                    [|ArrayPool<byte>.Shared.Return(buf)|];
                    return [|badSlice|][0];
                }

                public static byte SafePoolUsage(int len)
                {
                    byte[] buf = ArrayPool<byte>.Shared.Rent(len);
                    try
                    {
                        Span<byte> slice = buf.AsSpan(0, len);
                        return slice[0];
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                }
            }
            """;

        CompileAssert.VerifySpans(marked, ArrayPoolSafetyAnalyzer.DiagnosticId);
    }

    [Fact]
    public void ReadOnlyMemorySafety_MemoryMarshalEscapeHatches_ExactSpans_FE0440()
    {
        const string marked = """
            using System;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;

            public static class Demo
            {
                public static void BadEscapes(ReadOnlyMemory<byte> rom, ReadOnlySpan<byte> ros)
                {
                    _ = [|MemoryMarshal.AsMemory(rom)|];
                    _ = [|MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(ros), ros.Length)|];
                    ref byte r = ref [|Unsafe.AsRef(in MemoryMarshal.GetReference(ros))|];
                    _ = r;
                }
            }
            """;

        CompileAssert.VerifySpans(marked, ReadOnlyMemorySafetyAnalyzer.DiagnosticId);
    }

    [Fact]
    public void InlineArraySafety_ByValueParameter_ExactSpan_FE0441()
    {
        const string marked = """
            using System;
            using System.Runtime.CompilerServices;

            [InlineArray(16)]
            public struct Buffer16
            {
                private byte _element0;
            }

            public static class Demo
            {
                public static byte BadByValue(Buffer16 [|buf|]) => buf[0];
                public static byte SafeByRef(ref Buffer16 buf) => buf[0];
                public static byte SafeByIn(in Buffer16 buf) => buf[0];
                public static byte SafeAsSpan(ReadOnlySpan<byte> buf) => buf[0];
            }
            """;

        CompileAssert.VerifySpans(marked, InlineArraySafetyAnalyzer.DiagnosticId);
    }

    [Fact]
    public void UpgradedMemoryRules_UnboundedStackalloc_PinLeak_SpanSliceCopyTo_AndMutableMemoryThreadCapture()
    {
        const string stackallocMarked = """
            using System;

            public static class Demo
            {
                public static int Run(int n)
                {
                    Span<byte> a = stackalloc byte[64];
                    Span<byte> b = [|stackalloc byte[n]|];
                    if (n <= 128)
                    {
                        Span<byte> c = stackalloc byte[n];
                        return a.Length + b.Length + c.Length;
                    }

                    return a.Length + b.Length;
                }
            }
            """;
        CompileAssert.VerifySpans(stackallocMarked, MemorySafetyAnalyzer.DanglingPointerOrStackallocDiagnosticId);

        const string pinLeakMarked = """
            using System;
            using System.Buffers;

            public static class Demo
            {
                public static void BadPin(Memory<byte> mem)
                {
                    MemoryHandle [|h = mem.Pin()|];
                    _ = h.GetHashCode();
                }

                public static void SafePin(Memory<byte> mem)
                {
                    using MemoryHandle h = mem.Pin();
                    _ = h.GetHashCode();
                }
            }
            """;
        CompileAssert.VerifySpans(pinLeakMarked, ResourceLeakAnalyzer.ResourceLeakDiagnosticId);

        const string spanSliceAndCopy = """
            using System;
            using System.Threading.Tasks;
            using Ferrous;

            public static class Demo
            {
                [NoThrow]
                public static void BadSpanOps(ReadOnlySpan<byte> src, Span<byte> dst, int start)
                {
                    _ = src.Slice(start);
                    src.CopyTo(dst);
                }

                public static void BadMemoryCapture(Memory<byte> mutMem, ReadOnlyMemory<byte> roMem)
                {
                    _ = Task.Run(() => mutMem.Span[0] = 1);
                    _ = Task.Run(() => _ = roMem.Length);
                }
            }
            """;
        CompileResult res = CompileAssert.Fails(spanSliceAndCopy, FerrousDiagnostics.UncheckedIndexing, FerrousDiagnostics.ThrowingBclCallInNoThrow, FerrousDiagnostics.ThreadConfinedCapture);
        Assert.Single(res.Diagnostics, static d => d.Id == FerrousDiagnostics.ThreadConfinedCapture);
    }

    [Fact]
    public void ArrayPool_AsMemoryWithRangeOrSlice_DoesNotReportFE0439()
    {
        const string code = """
            using System;
            using System.Buffers;

            public static class PooledSliceCases
            {
                public static int SliceWithRangeAndMethod(int count)
                {
                    byte[] arr = ArrayPool<byte>.Shared.Rent(count);
                    try
                    {
                        Memory<byte> mem = arr.AsMemory()[..count];
                        Span<byte> span = arr.AsSpan().Slice(0, count);
                        return mem.Length + span.Length;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(arr);
                    }
                }
            }
            """;

        CompileAssert.Succeeds(code);
    }
}
