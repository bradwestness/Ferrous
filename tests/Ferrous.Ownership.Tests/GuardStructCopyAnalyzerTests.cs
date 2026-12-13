using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Ownership.Tests;

public sealed class GuardStructCopyAnalyzerTests
{
    private const string Preamble = """
        using System;
        using Ferrous;

        [MustUse("Dispose guard")]
        public struct FakeAsyncGuard : IDisposable
        {
            public int Token { get; init; }
            public void Dispose() { }
        }

        [MustUse("Dispose ref guard")]
        public ref struct FakeSyncGuard
        {
            public void Dispose() { }
        }

        [MustUse("Non-disposable result")]
        public readonly struct FakeResult
        {
            public int Value { get; init; }
        }

        public struct UnannotatedDisposable : IDisposable
        {
            public void Dispose() { }
        }
        """;

    [Fact]
    public async Task CopyingMustUseDisposableGuardStruct_ViaLocalFieldArgWithBoxOrTuple_ReportsFE0205()
    {
        string code = Preamble + """

            public sealed class Holder
            {
                private FakeAsyncGuard _stored;

                public void BadCopies()
                {
                    using var guard = Acquire();
                    var copy1 = guard;          // FE0205 (variable initializer)
                    _stored = guard;            // FE0205 (simple assignment)
                    TakeByValue(guard);         // FE0205 (by-value argument)
                    var copy2 = guard with { }; // FE0205 (with expression)
                    IDisposable boxed = guard;  // FE0205 (boxing conversion)
                    var tuple = (guard, 1);     // FE0205 (tuple element)
                    _ = copy1;
                    _ = copy2;
                    _ = boxed;
                    _ = tuple;
                }

                public void BadRefStructCopies()
                {
                    using var sync = AcquireSync();
                    var copy = sync;            // FE0205 (ref struct local copy)
                    TakeSyncByValue(sync);      // FE0205 (ref struct by-value arg)
                    _ = copy;
                }

                private static FakeAsyncGuard Acquire() => new();
                private static FakeSyncGuard AcquireSync() => new();
                private static void TakeByValue(FakeAsyncGuard g) => g.Dispose();
                private static void TakeSyncByValue(FakeSyncGuard g) => g.Dispose();
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(8, fe0205.Length);
        foreach (Diagnostic diag in fe0205)
        {
            string msg = diag.GetMessage(CultureInfo.InvariantCulture);
            Assert.Contains("help:", msg, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LegitimateGuardPatterns_UsingRefInReturnOutAndNonGuards_ReportNoFE0205()
    {
        string code = Preamble + """

            public sealed class ValidUsage
            {
                public FakeAsyncGuard GoodFactoryReturn()
                {
                    var guard = Acquire();
                    return guard;
                }

                public bool GoodTryAcquire(out FakeAsyncGuard guard)
                {
                    var local = Acquire();
                    guard = local;
                    return true;
                }

                public void GoodSingleOwnerAndBorrows()
                {
                    using var guard = Acquire();
                    TakeByIn(in guard);
                    _ = guard.Token;

                    var manual = Acquire();
                    try
                    {
                        TakeByRef(ref manual);
                        _ = manual.Token;
                    }
                    finally
                    {
                        manual.Dispose();
                    }

                    var scoped = Acquire();
                    using (scoped)
                    {
                        _ = scoped.Token;
                    }

                    var sync = AcquireSync();
                    try
                    {
                        TakeSyncByRef(ref sync);
                    }
                    finally
                    {
                        sync.Dispose();
                    }

                    // Non-disposable [MustUse] struct (like Result<T, E>) is fine to copy.
                    var res = new FakeResult { Value = 1 };
                    var resCopy = res;
                    _ = resCopy;

                    // Unannotated disposable struct is not flagged by FE0205.
                    var plain = new UnannotatedDisposable();
                    var plainCopy = plain;
                    plainCopy.Dispose();
                    plain.Dispose();
                }

                private static FakeAsyncGuard Acquire() => new();
                private static FakeSyncGuard AcquireSync() => new();
                private static void TakeByRef(ref FakeAsyncGuard g) => _ = g.Token;
                private static void TakeByIn(in FakeAsyncGuard g) => _ = g.Token;
                private static void TakeSyncByRef(ref FakeSyncGuard g) { }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Empty(diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId));
    }

    [Fact]
    public async Task GuardStructCopyAnalyzer_ParenthesizedBoxAndMultipleAttributes_ReportsFE0205()
    {
        const string code = """
            using System;
            using Ferrous;

            public interface IMarker { }

            [Serializable]
            [MustUse]
            public readonly struct AnnotatedGuard : IMarker, IDisposable
            {
                public void Dispose() { }
            }

            [Serializable]
            public readonly struct UnannotatedOnly : IMarker
            {
            }

            public static class Caller
            {
                public static void BadCopies()
                {
                    using var guard = new AnnotatedGuard();
                    var copy1 = (guard);
                    object boxed = (guard);
                    _ = copy1;
                    _ = boxed;

                    var other = new UnannotatedOnly();
                    var okCopy = (other);
                    _ = okCopy;
                }

                public static AnnotatedGuard GoodParenthesizedReturn()
                {
                    var guard = new AnnotatedGuard();
                    return (guard);
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Equal(2, diagnostics.Count(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId));
    }

    [Fact]
    public async Task CopyingMutableBclGuardStructs_MemoryHandleLockScopeAndAsyncFlowControl_ReportsFE0205()
    {
        const string code = """
            using System;
            using System.Buffers;
            using System.Threading;

            public sealed class BclGuardCopies
            {
                private MemoryHandle _fieldHandle;

                public void BadBclCopies(Memory<byte> memory, Lock gate)
                {
                    using MemoryHandle handle = memory.Pin();
                    MemoryHandle handleCopy = handle;         // FE0205 (local copy)
                    _fieldHandle = handle;                    // FE0205 (field assignment)
                    TakeHandle(handle);                       // FE0205 (by-value argument)
                    IDisposable boxedHandle = handle;         // FE0205 (boxing conversion)
                    var tuple = (handle, 1);                  // FE0205 (tuple element)
                    _ = handleCopy;
                    _ = boxedHandle;
                    _ = tuple;

                    using Lock.Scope scope = gate.EnterScope();
                    Lock.Scope scopeCopy = scope;             // FE0205 (ref struct copy)
                    TakeScope(scope);                         // FE0205 (ref struct by-value arg)
                    _ = scopeCopy;

                    using AsyncFlowControl flow = ExecutionContext.SuppressFlow();
                    AsyncFlowControl flowCopy = flow;         // FE0205 (local copy)
                    _ = flowCopy;
                }

                private static void TakeHandle(MemoryHandle h) => h.Dispose();
                private static void TakeScope(Lock.Scope s) => s.Dispose();
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(8, fe0205.Length);
    }

    [Fact]
    public async Task LegitimateBclGuardPatternsAndNonGuardBclStructs_ReportNoFE0205()
    {
        const string code = """
            using System;
            using System.Buffers;
            using System.Collections.Generic;
            using System.Threading;

            public sealed class ValidBclUsage
            {
                private MemoryHandle _ownedHandle;
                private CancellationTokenRegistration _reg;

                public MemoryHandle PinAndReturn(Memory<byte> memory)
                {
                    MemoryHandle handle = memory.Pin();
                    return handle;
                }

                public bool TryPin(Memory<byte> memory, out MemoryHandle handle)
                {
                    MemoryHandle local = memory.Pin();
                    handle = local;
                    return true;
                }

                public void GoodPatterns(Memory<byte> memory, Lock gate, CancellationToken ct)
                {
                    _ownedHandle = memory.Pin();
                    _ownedHandle.Dispose();

                    using MemoryHandle pinned = memory.Pin();
                    InspectByIn(in pinned);

                    MemoryHandle manualPin = memory.Pin();
                    try
                    {
                        InspectByRef(ref manualPin);
                    }
                    finally
                    {
                        manualPin.Dispose();
                    }

                    using (gate.EnterScope())
                    {
                    }

                    Lock.Scope scope = gate.EnterScope();
                    try
                    {
                        InspectScopeByRef(ref scope);
                    }
                    finally
                    {
                        scope.Dispose();
                    }

                    using AsyncFlowControl flow = ExecutionContext.SuppressFlow();
                    _ = flow == default;

                    // CancellationTokenRegistration and List<T>.Enumerator are intentionally excluded (idempotent / no-op Dispose).
                    CancellationTokenRegistration reg = ct.Register(static () => { });
                    _reg = reg;
                    CancellationTokenRegistration regCopy = reg;
                    regCopy.Dispose();

                    var list = new List<int> { 1, 2 };
                    List<int>.Enumerator e1 = list.GetEnumerator();
                    List<int>.Enumerator e2 = e1;
                    e2.Dispose();
                    e1.Dispose();
                }

                private static unsafe void InspectByIn(in MemoryHandle h) => _ = h.Pointer is not null;
                private static unsafe void InspectByRef(ref MemoryHandle h) => _ = h.Pointer is not null;
                private static void InspectScopeByRef(ref Lock.Scope s) => _ = s;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, allowUnsafe: true);
        Assert.Empty(diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId));
    }

    [Fact]
    public async Task RefAliasesAndRefReassignments_ReportNoFE0205_WhileByValueCopyOfAliasReportsFE0205()
    {
        const string code = """
            using System;
            using System.Buffers;
            using System.Threading;

            public ref struct RefFieldHolder
            {
                private ref MemoryHandle _refHandle;

                public RefFieldHolder(ref MemoryHandle handle)
                {
                    _refHandle = ref handle;
                }

                public void Rebind(ref MemoryHandle other)
                {
                    _ = other;
                    _refHandle = ref _refHandle;
                }
            }

            public sealed class RefAliasTests
            {
                public unsafe void ValidRefAliases(Memory<byte> m1, Memory<byte> m2, Lock g1, Lock g2)
                {
                    using MemoryHandle usingHandle = m1.Pin();
                    ref readonly MemoryHandle roUsing = ref usingHandle;
                    _ = roUsing.Pointer is null;

                    MemoryHandle h1 = m1.Pin();
                    MemoryHandle h2 = m2.Pin();
                    try
                    {
                        ref MemoryHandle alias = ref h1;
                        ref readonly MemoryHandle ro = ref h1;
                        alias = ref h2;
                        _ = ro.Pointer is null;

                        var holder = new RefFieldHolder(ref h1);
                        holder.Rebind(ref h2);
                    }
                    finally
                    {
                        h1.Dispose();
                        h2.Dispose();
                    }

                    Lock.Scope s1 = g1.EnterScope();
                    Lock.Scope s2 = g2.EnterScope();
                    try
                    {
                        ref Lock.Scope sr = ref s1;
                        sr = ref s2;
                    }
                    finally
                    {
                        s2.Dispose();
                        s1.Dispose();
                    }
                }

                public bool BadCopyFromRefAlias(Memory<byte> m, out MemoryHandle outHandle)
                {
                    MemoryHandle h = m.Pin();
                    try
                    {
                        ref MemoryHandle alias = ref h;
                        MemoryHandle copy = alias; // FE0205 #1
                        outHandle = alias;         // FE0205 #2
                        _ = copy;
                        return true;
                    }
                    finally
                    {
                        h.Dispose();
                    }
                }

                public MemoryHandle BadReturnRefAlias(Memory<byte> m)
                {
                    MemoryHandle h = m.Pin();
                    try
                    {
                        ref MemoryHandle alias = ref h;
                        return alias; // FE0205 #3
                    }
                    finally
                    {
                        h.Dispose();
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, allowUnsafe: true);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(3, fe0205.Length);
    }

    [Fact]
    public async Task TupleDeconstructionTargets_ReportNoFE0205_WhileRhsGuardCopyStillReportsFE0205()
    {
        const string code = """
            using System;
            using System.Buffers;

            public sealed class DeconstructionTests
            {
                private MemoryHandle _handle;
                private int _len;
                private bool _ok;

                public void ValidDeconstructions(Memory<byte> m1, Memory<byte> m2)
                {
                    (_handle, _len) = PinAndMeasure(m1);
                    _handle.Dispose();

                    MemoryHandle h1;
                    MemoryHandle h2;
                    (h1, h2) = (m1.Pin(), m2.Pin());
                    h1.Dispose();
                    h2.Dispose();

                    MemoryHandle h3;
                    (h3, var len) = PinAndMeasure(m1);
                    h3.Dispose();
                    _ = len;

                    ((_handle, _len), _ok) = (PinAndMeasure(m1), true);
                    _handle.Dispose();
                    _ = _ok;

                    var (a, b) = (m1.Pin(), m2.Pin());
                    a.Dispose();
                    b.Dispose();
                }

                public void BadRhsCopyInDeconstruction(Memory<byte> m)
                {
                    using MemoryHandle existing = m.Pin();
                    MemoryHandle dest;
                    (dest, _) = (existing, 1); // FE0205 on existing only (not dest)
                    _ = dest;
                }

                private static (MemoryHandle, int) PinAndMeasure(Memory<byte> m) => (m.Pin(), m.Length);
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Single(fe0205);
    }

    [Fact]
    public async Task ConvertedInRefReadOnlyArgumentsAndChainedBoxedArguments_ReportExactFE0205WithoutDuplicates()
    {
        const string code = """
            using System;
            using System.Buffers;

            public sealed class ArgumentConversionTests
            {
                public void Cases(Memory<byte> m)
                {
                    using MemoryHandle handle = m.Pin();
                    MemoryHandle? nullableHandle = null;

                    // Valid direct borrows (0 diagnostics)
                    InspectInHandle(handle);
                    InspectInHandle(in handle);
                    InspectRefReadOnlyHandle(in handle);
                    InspectInNullable(in nullableHandle);

                    MemoryHandle manual = m.Pin();
                    try
                    {
                        InspectRefReadOnlyHandle(ref manual);
                    }
                    finally
                    {
                        manual.Dispose();
                    }

                    // Boxed / lifted in & ref readonly arguments (4 diagnostics)
                    InspectInDisposable(handle);          // FE0205 #1
                    InspectRefReadOnlyDisposable(handle); // FE0205 #2
                    InspectInObject(handle);              // FE0205 #3
                    InspectInNullable(handle);            // FE0205 #4

                    // Chained and parenthesized boxed arguments (2 diagnostics, no duplicates)
                    TakeObject((IDisposable)handle);      // FE0205 #5
                    TakeDisposable(((IDisposable)handle));// FE0205 #6
                }

                private static void InspectInHandle(in MemoryHandle h) { }
                private static void InspectRefReadOnlyHandle(ref readonly MemoryHandle h) { }
                private static void InspectInDisposable(in IDisposable d) => d.Dispose();
                private static void InspectRefReadOnlyDisposable(ref readonly IDisposable d) => d.Dispose();
                private static void InspectInObject(in object o) => _ = o;
                private static void InspectInNullable(in MemoryHandle? h) => _ = h.HasValue;
                private static void TakeObject(object o) => _ = o;
                private static void TakeDisposable(IDisposable d) => d.Dispose();
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(6, fe0205.Length);
    }

    [Fact]
    public async Task ReturnYieldReturnAndUsingOutAssignment_EnforceOwnershipTransferRules()
    {
        const string code = """
            using System;
            using System.Buffers;
            using System.Collections.Generic;

            public sealed class ReturnAndYieldTests
            {
                private MemoryHandle _fieldHandle;

                // Valid patterns (0 diagnostics)
                public ref MemoryHandle GetHandleRef() => ref _fieldHandle;
                public ref readonly MemoryHandle GetHandleReadOnlyRef() => ref _fieldHandle;
                public MemoryHandle PassByValueParam(MemoryHandle owned) => owned;
                public MemoryHandle? MoveLocalToNullable(Memory<byte> m)
                {
                    MemoryHandle local = m.Pin();
                    return local;
                }

                public void LocalRefFunctionInsideByValueMethod()
                {
                    ref MemoryHandle GetLocalRef() => ref _fieldHandle;
                    _ = GetLocalRef().Equals(default);
                }

                public IEnumerable<MemoryHandle> ValidYieldFresh(Memory<byte> m)
                {
                    yield return m.Pin();
                }

                // Bad patterns (9 diagnostics)
                public MemoryHandle BadReturnField() => _fieldHandle;                        // FE0205 #1
                public MemoryHandle BadReturnInParam(in MemoryHandle h) => h;                // FE0205 #2
                public MemoryHandle BadReturnRefParam(ref MemoryHandle h) => h;              // FE0205 #3
                public MemoryHandle BadReturnOutParam(Memory<byte> m, out MemoryHandle h)
                {
                    h = m.Pin();
                    return h;                                                                // FE0205 #4
                }

                public MemoryHandle BadReturnUsingLocal(Memory<byte> m)
                {
                    using MemoryHandle h = m.Pin();
                    return h;                                                                // FE0205 #5
                }

                public MemoryHandle BadReturnEnclosingUsingStatement(Memory<byte> m)
                {
                    MemoryHandle h = m.Pin();
                    using (h)
                    {
                        return h;                                                            // FE0205 #6
                    }
                }

                public bool BadOutAssignUsingLocal(Memory<byte> m, out MemoryHandle handle)
                {
                    using MemoryHandle local = m.Pin();
                    handle = local;                                                          // FE0205 #7
                    return true;
                }

                public IEnumerable<MemoryHandle> BadYieldReturnLocal(Memory<byte> m)
                {
                    using MemoryHandle h = m.Pin();
                    yield return h;                                                          // FE0205 #8
                }

                public ref MemoryHandle BadByValueLocalFunctionInsideRefMethod()
                {
                    MemoryHandle CopyField() => _fieldHandle;                                // FE0205 #9
                    _ = CopyField();
                    return ref _fieldHandle;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(9, fe0205.Length);
    }

    [Fact]
    public async Task CollectionExpressionsArrayFieldPropertyInitializersDelegateBoxingAndPatterns_ReportFE0205()
    {
        const string code = """
            using System;
            using System.Buffers;
            using System.Collections.Generic;
            using System.Threading;

            public sealed class PrimaryCtorHolder(MemoryHandle h)
            {
                private readonly MemoryHandle _a = h;     // FE0205 #1 (field initializer)
                public MemoryHandle Prop { get; } = h;    // FE0205 #2 (property initializer)
                public ref readonly MemoryHandle Handle => ref _a;
            }

            public sealed class ExtendedCopySites
            {
                public void BadSites(Memory<byte> m, CancellationToken ct, PrimaryCtorHolder holder)
                {
                    using MemoryHandle h = m.Pin();

                    MemoryHandle[] colArr = [h];          // FE0205 #3 (collection expression)
                    List<MemoryHandle> colList = [h];     // FE0205 #4 (collection expression)
                    IDisposable[] boxedCol = [h];         // FE0205 #5 (boxed collection expression, no dup)
                    var arrayInit = new[] { h };          // FE0205 #6 (array initializer)
                    TakeParams(h);                        // FE0205 #7 (params array initializer)

                    Action del = h.Dispose;               // FE0205 #8 (delegate method-group boxing)
                    using var reg = ct.Register(h.Dispose); // FE0205 #9 (delegate boxing in arg)

                    if (h is var copy1) { _ = copy1; }               // FE0205 #10 (var pattern)
                    if (h is MemoryHandle copy2) { _ = copy2; }      // FE0205 #11 (declaration pattern)
                    if (h is IDisposable boxed) { _ = boxed; }       // FE0205 #12 (boxing declaration pattern)
                    if (h is { } copy3) { _ = copy3; }               // FE0205 #13 (recursive pattern)

                    MemoryHandle? nullable = m.Pin();
                    if (nullable is { } copy4) { _ = copy4; }        // FE0205 #14 (nullable recursive pattern)

                    switch (h)
                    {
                        case var copy5:                              // FE0205 #15 (switch pattern)
                            _ = copy5;
                            break;
                    }

                    _ = h switch { var copy6 => copy6 };             // FE0205 #16 (switch expression pattern)

                    if (holder is { Handle: var copy7 }) { _ = copy7; } // FE0205 #17 (property subpattern)

                    _ = (colArr, colList, boxedCol, arrayInit, del);
                }

                public void ValidNonCopyingPatternsAndFreshCollections(Memory<byte> m)
                {
                    using MemoryHandle h = m.Pin();
                    if (h is { }) { }
                    if (h is MemoryHandle _) { }
                    if (TryPinNullable(m) is { } owned)
                    {
                        using (owned) { }
                    }

                    MemoryHandle[] fresh = [m.Pin()];
                    _ = fresh;
                }

                private static void TakeParams(params MemoryHandle[] hs) => _ = hs.Length;
                private static MemoryHandle? TryPinNullable(Memory<byte> m) => m.Pin();
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(17, fe0205.Length);
    }

    [Fact]
    public async Task CapturedLocalsParametersPrimaryCtorAndUsingParam_ReportFE0205()
    {
        const string code = """
            using System;
            using System.Buffers;

            public delegate bool TryStealDelegate(out MemoryHandle dst);

            public sealed class PrimaryCtorCapture(MemoryHandle h) : IDisposable
            {
                public MemoryHandle Get() => h;               // FE0205 #1 (captured primary-ctor param in method return)
                public MemoryHandle Prop => h;                // FE0205 #2 (captured primary-ctor param in property getter)
                public void UseCaptured()
                {
                    using (h) { }                             // FE0205 #3 (captured primary-ctor param in using)
                }

                public void Dispose() => h.Dispose();
            }

            public sealed class ClosureAndUsingParamTests
            {
                public void ValidInnerMoves(Memory<byte> m)
                {
                    Func<MemoryHandle> freshLambda = () =>
                    {
                        MemoryHandle inner = m.Pin();
                        return inner;
                    };

                    Func<MemoryHandle, MemoryHandle> identity = p => p;

                    MemoryHandle LocalFactory()
                    {
                        MemoryHandle inner = m.Pin();
                        return inner;
                    }

                    MemoryHandle LocalForward(MemoryHandle p) => p;

                    _ = (freshLambda, identity, LocalFactory(), LocalForward(m.Pin()));
                }

                public void BadCaptures(Memory<byte> m, MemoryHandle ownedParam)
                {
                    MemoryHandle local = m.Pin();
                    try
                    {
                        Func<MemoryHandle> stealLocal = () => local;             // FE0205 #4 (captured local in lambda)
                        Func<MemoryHandle> stealParam = () => ownedParam;        // FE0205 #5 (captured param in lambda)
                        MemoryHandle LocalSteal() => local;                      // FE0205 #6 (captured local in local function)
                        MemoryHandle LocalStealParam() => ownedParam;            // FE0205 #7 (captured param in local function)
                        TryStealDelegate lambdaOut = (out MemoryHandle dst) =>
                        {
                            dst = local;                                         // FE0205 #8 (captured local to lambda out param)
                            return true;
                        };
                        bool LocalOut(out MemoryHandle dst)
                        {
                            dst = local;                                         // FE0205 #9 (captured local to local func out param)
                            return true;
                        }

                        _ = stealLocal;
                        _ = stealParam;
                        _ = LocalSteal();
                        _ = LocalStealParam();
                        _ = lambdaOut;
                        _ = LocalOut(out _);
                    }
                    finally
                    {
                        local.Dispose();
                    }
                }

                public MemoryHandle BadReturnParameterInsideUsing(MemoryHandle param)
                {
                    using (param)
                    {
                        return param;                                            // FE0205 #10 (returning param managed by using)
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(10, fe0205.Length);
    }

    [Fact]
    public async Task ForeachTupleDeconstructionLoopVariables_ReportNoFE0205_WhileCopyingInsideBodyReportsFE0205()
    {
        const string code = """
            using System;
            using System.Buffers;
            using System.Collections.Generic;

            public sealed class ForeachDeconstructionTests
            {
                public void ValidForeachDeconstruction(Memory<byte> m)
                {
                    foreach (var (handle, len) in GetFreshPins(m))
                    {
                        using (handle)
                        {
                            _ = len;
                        }
                    }

                    foreach ((MemoryHandle handle, int len) in GetFreshPins(m))
                    {
                        using (handle)
                        {
                            _ = len;
                        }
                    }

                    foreach (var ((handle, len), flag) in GetNestedFreshPins(m))
                    {
                        using (handle)
                        {
                            _ = (len, flag);
                        }
                    }
                }

                public void BadCopyInsideForeach(Memory<byte> m)
                {
                    foreach (var (handle, len) in GetFreshPins(m))
                    {
                        MemoryHandle copy = handle; // FE0205 #1 (reading loop variable by value)
                        using (handle)
                        {
                            _ = copy;
                            _ = len;
                        }
                    }
                }

                private static IEnumerable<(MemoryHandle Handle, int Len)> GetFreshPins(Memory<byte> m)
                {
                    yield return (m.Pin(), m.Length);
                }

                private static IEnumerable<((MemoryHandle Handle, int Len) Pair, bool Flag)> GetNestedFreshPins(Memory<byte> m)
                {
                    yield return ((m.Pin(), m.Length), true);
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Single(fe0205);
    }

    [Fact]
    public async Task FreshValueTypeFactoryUnwrapping_ReportNoFE0205_WhileExistingWrapperAndRefStorageReportFE0205()
    {
        const string code = """
            using System;
            using System.Buffers;

            public readonly struct GuardBox
            {
                public MemoryHandle Handle { get; init; }
            }

            public sealed class ReferenceHolder
            {
                public MemoryHandle Handle { get; }
            }

            public sealed class FactoryUnwrapTests
            {
                public void ValidFreshValueTypeUnwraps(Memory<byte> m)
                {
                    using MemoryHandle owned1 = TryPinNullable(m)!.Value;
                    using MemoryHandle owned2 = PinAndMeasure(m).Handle;
                    using MemoryHandle owned3 = CreateBox(m).Handle;
                    using MemoryHandle? owned4 = CreateNullableBox(m)?.Handle;
                    _ = owned1;
                    _ = owned2;
                    _ = owned3;
                    _ = owned4;
                }

                public void BadExistingStorageUnwraps(Memory<byte> m)
                {
                    MemoryHandle? existingNullable = m.Pin();
                    using MemoryHandle copy1 = existingNullable.Value;         // FE0205 #1

                    var existingTuple = PinAndMeasure(m);
                    using MemoryHandle copy2 = existingTuple.Handle;           // FE0205 #2

                    var existingBox = CreateBox(m);
                    using MemoryHandle copy3 = existingBox.Handle;             // FE0205 #3

                    GuardBox? existingNullableBox = CreateBox(m);
                    using MemoryHandle? copy4 = existingNullableBox?.Handle;   // FE0205 #4

                    MemoryHandle[] array = [m.Pin()];
                    using MemoryHandle copy5 = array.AsSpan()[0];              // FE0205 #5 (ref-returning Span indexer)

                    using MemoryHandle copy6 = GetReferenceHolder().Handle;    // FE0205 #6 (heap reference holder)

                    _ = copy1;
                    _ = copy2;
                    _ = copy3;
                    _ = copy4;
                    _ = copy5;
                    _ = copy6;
                }

                private static MemoryHandle? TryPinNullable(Memory<byte> m) => m.Pin();
                private static (MemoryHandle Handle, int Len) PinAndMeasure(Memory<byte> m) => (m.Pin(), m.Length);
                private static GuardBox CreateBox(Memory<byte> m) => new() { Handle = m.Pin() };
                private static GuardBox? CreateNullableBox(Memory<byte> m) => new() { Handle = m.Pin() };
                private static ReferenceHolder GetReferenceHolder() => new();
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(6, fe0205.Length);
    }

    [Fact]
    public async Task ExpressionFormUsingStatements_ReportFE0205ForNonOwnedOrAlreadyManagedGuards()
    {
        const string code = """
            using System;
            using System.Buffers;
            using System.Threading;

            public sealed class UsingExpressionTests
            {
                private MemoryHandle _fieldHandle;

                public void ValidUsingExpressions(Memory<byte> m, MemoryHandle ownedParam, Lock gate)
                {
                    MemoryHandle local = m.Pin();
                    using (local) { }

                    using (ownedParam) { }
                    using (m.Pin()) { }
                    using (gate.EnterScope()) { }
                }

                public void BadUsingExpressions(
                    Memory<byte> m,
                    in MemoryHandle inParam,
                    ref MemoryHandle refParam,
                    MemoryHandle ownedParam,
                    MemoryHandle[] arr)
                {
                    using (_fieldHandle) { }               // FE0205 #1
                    using (inParam) { }                    // FE0205 #2
                    using (refParam) { }                   // FE0205 #3
                    using (arr[0]) { }                     // FE0205 #4

                    using MemoryHandle alreadyUsing = m.Pin();
                    using (alreadyUsing) { }               // FE0205 #5

                    MemoryHandle manual = m.Pin();
                    try
                    {
                        ref MemoryHandle refAlias = ref manual;
                        using (refAlias) { }               // FE0205 #6
                    }
                    finally
                    {
                        manual.Dispose();
                    }

                    MemoryHandle doubleScoped = m.Pin();
                    using (doubleScoped)
                    {
                        using (doubleScoped) { }           // FE0205 #7
                    }

                    using (ownedParam)
                    {
                        using (ownedParam) { }             // FE0205 #8
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(8, fe0205.Length);
    }

    [Fact]
    public async Task BranchingCoalesceConditionalAccessAndExplicitGuardCasts_ReportFE0205WithoutDuplicates()
    {
        const string code = """
            using System;
            using System.Buffers;

            public sealed class HandleHolder
            {
                public MemoryHandle Handle { get; }
                public MemoryHandle PinFresh(Memory<byte> m) => m.Pin();
            }

            public sealed class BranchingAndCastTests
            {
                private MemoryHandle _field1;
                private MemoryHandle _field2;

                public void ValidFreshBranchesAndRefTernary(Memory<byte> m, bool cond, int n, HandleHolder? holder)
                {
                    using MemoryHandle f1 = cond ? m.Pin() : m.Pin();
                    using MemoryHandle f2 = TryPinNullable(m) ?? m.Pin();
                    using MemoryHandle f3 = n switch { 0 => m.Pin(), _ => m.Pin() };
                    using MemoryHandle? f4 = holder?.PinFresh(m);
                    MemoryHandle? freshMaybe = null;
                    freshMaybe ??= m.Pin();

                    using MemoryHandle r1 = m.Pin();
                    using MemoryHandle r2 = m.Pin();
                    InspectIn(cond ? ref r1 : ref r2);

                    _ = f1;
                    _ = f2;
                    _ = f3;
                    _ = f4;
                    _ = freshMaybe;
                }

                public MemoryHandle ValidConditionalReturnOfOwnedLocal(Memory<byte> m, bool cond)
                {
                    MemoryHandle local = m.Pin();
                    return cond ? local : m.Pin();
                }

                public MemoryHandle BadReturnConditionalFields(bool cond) =>
                    cond ? _field1 : _field2;                            // FE0205 #1, #2

                public void BadBranchesCoalesceAccessAndCasts(
                    Memory<byte> m,
                    bool cond,
                    int n,
                    HandleHolder? holder)
                {
                    using MemoryHandle h1 = m.Pin();
                    using MemoryHandle h2 = m.Pin();
                    MemoryHandle? maybe = m.Pin();

                    MemoryHandle c1 = cond ? h1 : h2;                    // FE0205 #3, #4
                    MemoryHandle c2 = maybe ?? h1;                       // FE0205 #5, #6
                    maybe ??= h1;                                        // FE0205 #7
                    MemoryHandle c3 = n switch { 0 => h1, _ => h2 };     // FE0205 #8, #9
                    MemoryHandle? c4 = holder?.Handle;                   // FE0205 #10
                    if (holder?.Handle is { } c5) { _ = c5; }            // FE0205 #11
                    MemoryHandle c6 = (MemoryHandle)h1;                  // FE0205 #12
                    MemoryHandle c7 = (MemoryHandle)maybe;               // FE0205 #13
                    IDisposable boxed1 = (MemoryHandle)h1;               // FE0205 #14 (no dup)
                    IDisposable boxed2 = cond ? h1 : h2;                 // FE0205 #15, #16 (no dup)
                    IDisposable? boxed3 = holder?.Handle;                // FE0205 #17 (no dup)
                    InspectIn(cond ? h1 : h2);                           // FE0205 #18, #19 (temp copy for in)

                    _ = c1;
                    _ = c2;
                    _ = c3;
                    _ = c4;
                    _ = c6;
                    _ = c7;
                    _ = boxed1;
                    _ = boxed2;
                    _ = boxed3;
                }

                private static MemoryHandle? TryPinNullable(Memory<byte> m) => m.Pin();
                private static void InspectIn(in MemoryHandle h) => _ = h.Equals(default);
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(19, fe0205.Length);
    }

    [Fact]
    public async Task StructAndRefStructMembersSelfAndValueTypePropertySubpatterns_ReportFE0205()
    {
        const string code = """
            using System;
            using System.Buffers;
            using System.Threading;
            using Ferrous;

            public struct PinnedBuffer : IDisposable
            {
                private MemoryHandle _handle;
                public MemoryHandle Handle => _handle;                      // FE0205 #1

                public PinnedBuffer(Memory<byte> m) => _handle = m.Pin();

                public void BadStructCopies()
                {
                    MemoryHandle c = _handle;                               // FE0205 #2
                    TakeByValue(_handle);                                   // FE0205 #3
                    IDisposable b = _handle;                                // FE0205 #4
                    using (_handle) { }                                     // FE0205 #5
                    _ = c;
                    _ = b;
                }

                public MemoryHandle Leak() => _handle;                      // FE0205 #6

                public void GoodStructBorrows()
                {
                    InspectIn(in _handle);
                    InspectRef(ref _handle);
                }

                public void Dispose() => _handle.Dispose();

                private static void TakeByValue(MemoryHandle h) => h.Dispose();
                private static void InspectIn(in MemoryHandle h) => _ = h.Equals(default);
                private static void InspectRef(ref MemoryHandle h) => _ = h.Equals(default);
            }

            public ref struct RefPinnedBuffer
            {
                private MemoryHandle _handle;
                private Lock.Scope _scope;

                public RefPinnedBuffer(Memory<byte> m, Lock gate)
                {
                    _handle = m.Pin();
                    _scope = gate.EnterScope();
                }

                public void BadRefStructCopies()
                {
                    MemoryHandle c1 = _handle;                              // FE0205 #7
                    Lock.Scope c2 = _scope;                                 // FE0205 #8
                    _ = c1;
                    _ = c2;
                }

                public void Dispose()
                {
                    _scope.Dispose();
                    _handle.Dispose();
                }
            }

            [MustUse("Dispose custom guard")]
            public struct SelfGuard : IDisposable
            {
                public void BadSelfCopies()
                {
                    SelfGuard c = this;                                     // FE0205 #9
                    TakeSelf(this);                                         // FE0205 #10
                    IDisposable boxed = this;                               // FE0205 #11
                    Action d = Dispose;                                     // FE0205 #12
                    using (this) { }                                        // FE0205 #13
                    _ = c;
                    _ = boxed;
                    _ = d;
                }

                public SelfGuard LeakSelf() => this;                        // FE0205 #14

                public void GoodSelfBorrow()
                {
                    InspectSelfIn(in this);
                    Dispose();
                }

                public void Dispose() { }

                private static void TakeSelf(SelfGuard g) => g.Dispose();
                private static void InspectSelfIn(in SelfGuard g) => _ = g.Equals(default);
            }

            public readonly struct PatternGuardBox
            {
                public MemoryHandle Handle { get; init; }
            }

            public sealed class OuterRefHolder
            {
                public PatternGuardBox Box { get; init; }
            }

            public readonly struct OuterStructHolder
            {
                public PatternGuardBox Box { get; init; }
                public OuterRefHolder RefHolder { get; init; }
            }

            public sealed class ValueTypePropertySubpatternTests
            {
                public void BadValueTypeSubpatterns(Memory<byte> m, OuterRefHolder outerClass)
                {
                    var existingBox = CreateBox(m);
                    if (existingBox is { Handle: var c1 }) { _ = c1; }                    // FE0205 #15

                    var existingTuple = (m.Pin(), 1);
                    if (existingTuple is { Item1: var c2 }) { _ = c2; }                   // FE0205 #16

                    PatternGuardBox? existingNullableBox = CreateBox(m);
                    if (existingNullableBox is { Handle: var c3 }) { _ = c3; }            // FE0205 #17

                    if (outerClass is { Box.Handle: var c4 }) { _ = c4; }                 // FE0205 #18

                    var existingOuterStruct = CreateOuterStruct(m);
                    if (existingOuterStruct is { Box.Handle: var c5 }) { _ = c5; }        // FE0205 #19

                    if (CreateOuterStruct(m) is { RefHolder: { Box: { Handle: var c6 } } })
                    {
                        _ = c6;                                                           // FE0205 #20
                    }
                }

                public void ValidFreshValueTypeSubpatterns(Memory<byte> m)
                {
                    if (CreateBox(m) is { Handle: var owned1 })
                    {
                        using (owned1) { }
                    }

                    if (CreateOuterStruct(m) is { Box.Handle: var owned2 })
                    {
                        using (owned2) { }
                    }

                    if (CreateNullableBox(m) is { Handle: var owned3 })
                    {
                        using (owned3) { }
                    }
                }

                private static PatternGuardBox CreateBox(Memory<byte> m) => new() { Handle = m.Pin() };
                private static PatternGuardBox? CreateNullableBox(Memory<byte> m) => new() { Handle = m.Pin() };
                private static OuterStructHolder CreateOuterStruct(Memory<byte> m) => new()
                {
                    Box = new() { Handle = m.Pin() },
                    RefHolder = new() { Box = new() { Handle = m.Pin() } },
                };
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(20, fe0205.Length);
    }

    [Fact]
    public async Task RefReturningMethodsImplicitIndexersAndInlineArrays_ReportFE0205ForCopiesOnly()
    {
        const string code = """
            using System;
            using System.Buffers;
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;

            public readonly struct RefBox
            {
                public MemoryHandle Handle { get; init; }
            }

            [InlineArray(2)]
            public struct HandleInlineBuffer
            {
                private MemoryHandle _element0;
            }

            public struct CustomIndexableBox
            {
                private Memory<byte> _memory;
                public CustomIndexableBox(Memory<byte> m) => _memory = m;
                public int Length => 1;
                public MemoryHandle this[int index] => _memory.Pin();
            }

            public sealed class RefMethodIndexerAndInlineArrayTests
            {
                private MemoryHandle _field;
                private RefBox _box;

                public ref MemoryHandle GetHandleRef() => ref _field;
                public ref readonly MemoryHandle GetHandleReadOnlyRef() => ref _field;
                public ref RefBox GetBoxRef() => ref _box;

                public MemoryHandle BadReturnRefMethod() => GetHandleRef();                        // FE0205 #1

                public unsafe void BadRefMethodIndexerAndInlineCopies(
                    Memory<byte> m,
                    Dictionary<int, MemoryHandle> dict,
                    List<MemoryHandle> list,
                    ImmutableArray<MemoryHandle> imm)
                {
                    MemoryHandle c1 = GetHandleRef();                                              // FE0205 #2
                    MemoryHandle c2 = GetHandleReadOnlyRef();                                      // FE0205 #3
                    TakeByValue(GetHandleRef());                                                   // FE0205 #4
                    using (GetHandleRef()) { }                                                     // FE0205 #5
                    IDisposable b1 = GetHandleRef();                                               // FE0205 #6
                    MemoryHandle c3 = GetBoxRef().Handle;                                          // FE0205 #7

                    MemoryHandle c4 = CollectionsMarshal.GetValueRefOrNullRef(dict, 1);            // FE0205 #8
                    MemoryHandle[] arr = [m.Pin()];
                    MemoryHandle c5 = MemoryMarshal.GetReference(arr.AsSpan());                    // FE0205 #9
                    MemoryHandle c6 = imm.ItemRef(0);                                              // FE0205 #10
                    fixed (MemoryHandle* ptr = arr)
                    {
                        MemoryHandle c7 = Unsafe.AsRef<MemoryHandle>(ptr);                         // FE0205 #11
                        _ = c7;
                    }

                    MemoryHandle c8 = arr.AsSpan()[^1];                                            // FE0205 #12
                    ReadOnlySpan<MemoryHandle> roSpan = arr;
                    MemoryHandle c9 = roSpan[^1];                                                  // FE0205 #13
                    MemoryHandle c10 = list[^1];                                                   // FE0205 #14

                    HandleInlineBuffer inlineBuf = default;
                    inlineBuf[0] = m.Pin();
                    MemoryHandle c11 = inlineBuf[0];                                               // FE0205 #15
                    MemoryHandle c12 = inlineBuf[^1];                                              // FE0205 #16

                    CustomIndexableBox existingCustom = CreateCustomIndexable(m);
                    MemoryHandle c13 = existingCustom[^1];                                         // FE0205 #17

                    _ = c1;
                    _ = c2;
                    _ = b1;
                    _ = c3;
                    _ = c4;
                    _ = c5;
                    _ = c6;
                    _ = c8;
                    _ = c9;
                    _ = c10;
                    _ = c11;
                    _ = c12;
                    _ = c13;
                }

                public ref MemoryHandle ValidRefForward() => ref GetHandleRef();

                public unsafe void ValidBorrowsAndFreshIndexers(
                    Memory<byte> m,
                    Dictionary<int, MemoryHandle> dict,
                    ImmutableArray<MemoryHandle> imm)
                {
                    ref MemoryHandle r1 = ref GetHandleRef();
                    ref readonly MemoryHandle r2 = ref GetHandleReadOnlyRef();
                    r1 = ref GetHandleRef();
                    InspectIn(GetHandleRef());
                    InspectRef(ref GetHandleRef());
                    _ = GetHandleRef().Equals(default);
                    _ = r2.Equals(default);

                    ref MemoryHandle r3 = ref CollectionsMarshal.GetValueRefOrNullRef(dict, 1);
                    ref readonly MemoryHandle r4 = ref imm.ItemRef(0);
                    _ = r3.Equals(default);
                    _ = r4.Equals(default);

                    MemoryHandle[] arr = [m.Pin()];
                    ref MemoryHandle r5 = ref arr.AsSpan()[^1];
                    InspectIn(arr.AsSpan()[^1]);
                    _ = r5.Equals(default);

                    HandleInlineBuffer inlineBuf = default;
                    inlineBuf[0] = m.Pin();
                    ref MemoryHandle r6 = ref inlineBuf[0];
                    InspectIn(inlineBuf[0]);
                    _ = r6.Equals(default);

                    using MemoryHandle ownedFromFreshInline = CreateInlineBuffer(m)[0];
                    using MemoryHandle ownedFromFreshCustom = CreateCustomIndexable(m)[^1];
                    _ = ownedFromFreshInline;
                    _ = ownedFromFreshCustom;
                }

                private static HandleInlineBuffer CreateInlineBuffer(Memory<byte> m)
                {
                    HandleInlineBuffer buf = default;
                    buf[0] = m.Pin();
                    return buf;
                }

                private static CustomIndexableBox CreateCustomIndexable(Memory<byte> m) => new(m);
                private static void TakeByValue(MemoryHandle h) => h.Dispose();
                private static void InspectIn(in MemoryHandle h) => _ = h.Equals(default);
                private static void InspectRef(ref MemoryHandle h) => _ = h.Equals(default);
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code, allowUnsafe: true);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(17, fe0205.Length);
    }

    [Fact]
    public async Task DeconstructionAssignmentsPositionalSubpatternsAndListPatterns_ReportFE0205ForExistingStorage()
    {
        const string code = """
            using System;
            using System.Buffers;
            using System.Collections.Generic;
            using System.Collections.Immutable;

            public sealed record RecordClassHolder(MemoryHandle Handle, int Len);
            public readonly record struct RecordStructHolder(MemoryHandle Handle, int Len);

            public sealed class DeconstructionAndSubpatternTests
            {
                public void BadDeconstructionsAndSubpatterns(
                    Memory<byte> m,
                    RecordClassHolder recordClass,
                    MemoryHandle[] arr,
                    List<MemoryHandle> list,
                    ImmutableArray<MemoryHandle> imm)
                {
                    var pair = PinAndMeasure(m);
                    var (h1, _) = pair;                                            // FE0205 #1
                    MemoryHandle h2;
                    (h2, _) = pair;                                                // FE0205 #2
                    (IDisposable boxed1, _) = pair;                                // FE0205 #3

                    var (h3, _) = recordClass;                                     // FE0205 #4
                    (IDisposable boxed2, _) = recordClass;                         // FE0205 #5

                    var recordStruct = CreateRecordStruct(m);
                    var (h4, _) = recordStruct;                                    // FE0205 #6

                    var ((h5, _), _) = (pair, true);                               // FE0205 #7

                    if (pair is (var p1, _)) { _ = p1; }                           // FE0205 #8
                    if (pair is (IDisposable p2, _)) { _ = p2; }                   // FE0205 #9
                    _ = pair switch { (var p3, _) => p3 };                         // FE0205 #10
                    if (recordClass is (var p4, _)) { _ = p4; }                    // FE0205 #11
                    if (recordStruct is (var p5, _)) { _ = p5; }                   // FE0205 #12

                    if (arr is [var l1, ..]) { _ = l1; }                           // FE0205 #13
                    if (arr.AsSpan() is [var l2]) { _ = l2; }                      // FE0205 #14
                    if (list is [var l3]) { _ = l3; }                              // FE0205 #15
                    if (arr is [IDisposable l4, ..]) { _ = l4; }                   // FE0205 #16
                    if (imm is [var l5, ..]) { _ = l5; }                           // FE0205 #17

                    _ = h1;
                    _ = h2;
                    _ = boxed1;
                    _ = h3;
                    _ = boxed2;
                    _ = h4;
                    _ = h5;
                }

                public void ValidFreshDeconstructionsAndDiscards(Memory<byte> m)
                {
                    var (owned1, _) = PinAndMeasure(m);
                    owned1.Dispose();

                    var (owned2, _) = CreateRecordStruct(m);
                    owned2.Dispose();

                    var pair = PinAndMeasure(m);
                    var (_, len) = pair;
                    _ = len;

                    if (PinAndMeasure(m) is (var owned3, _))
                    {
                        using (owned3) { }
                    }

                    if (CreateRecordStruct(m) is (var owned4, _))
                    {
                        using (owned4) { }
                    }
                }

                private static (MemoryHandle Handle, int Len) PinAndMeasure(Memory<byte> m) => (m.Pin(), m.Length);
                private static RecordStructHolder CreateRecordStruct(Memory<byte> m) => new(m.Pin(), m.Length);
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(17, fe0205.Length);
    }

    [Fact]
    public async Task BranchingCoalescingAndSwitchUsingResources_BlockReturnOutAndNestedUsingOfManagedGuard()
    {
        const string code = """
            using System;
            using System.Buffers;

            public sealed class BranchingUsingResourceTests
            {
                public MemoryHandle BadReturnInsideConditionalUsing(Memory<byte> m, bool cond)
                {
                    MemoryHandle local = m.Pin();
                    using (cond ? local : m.Pin())
                    {
                        return local;                                      // FE0205 #1
                    }
                }

                public MemoryHandle BadReturnInsideCoalesceUsing(Memory<byte> m, MemoryHandle? maybe)
                {
                    MemoryHandle local = m.Pin();
                    using (maybe ?? local)
                    {
                        return local;                                      // FE0205 #2
                    }
                }

                public MemoryHandle BadReturnInsideSwitchUsing(Memory<byte> m, int n)
                {
                    MemoryHandle local = m.Pin();
                    using (n switch { 0 => local, _ => m.Pin() })
                    {
                        return local;                                      // FE0205 #3
                    }
                }

                public void BadNestedUsingAndOutInsideConditionalUsing(Memory<byte> m, bool cond, out MemoryHandle dst)
                {
                    MemoryHandle local = m.Pin();
                    using (cond ? local : m.Pin())
                    {
                        using (local) { }                                  // FE0205 #4
                        dst = local;                                       // FE0205 #5
                    }
                }

                public MemoryHandle BadReturnOwnedParamInsideConditionalUsing(Memory<byte> m, MemoryHandle ownedParam, bool cond)
                {
                    using (cond ? ownedParam : m.Pin())
                    {
                        return ownedParam;                                 // FE0205 #6
                    }
                }

                public void ValidSingleMoveIntoBranchingUsing(Memory<byte> m, MemoryHandle? maybe, bool cond, int n)
                {
                    MemoryHandle local1 = m.Pin();
                    using (cond ? local1 : m.Pin()) { }

                    MemoryHandle local2 = m.Pin();
                    using (maybe ?? local2) { }

                    MemoryHandle local3 = m.Pin();
                    using (n switch { 0 => local3, _ => m.Pin() }) { }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(6, fe0205.Length);
    }

    [Fact]
    public async Task BranchingInArgsPatternsSlicesAndInheritedDeconstructs_ReportExpectedFE0205()
    {
        const string code = """
            using System;
            using System.Buffers;

            public struct HandlePairStruct
            {
                public MemoryHandle Handle;
                public void Deconstruct(out MemoryHandle h, out int id) { h = default; id = 0; }
                public void Deconstruct(out MemoryHandle h, out int id, out int extra) { h = default; id = 0; extra = 0; }
            }

            public class BaseDeconstructHolder
            {
                public MemoryHandle Handle { get; }
                public void Deconstruct(out MemoryHandle h, out int id) { h = default; id = 0; }
            }

            public sealed class DerivedDeconstructHolder : BaseDeconstructHolder
            {
            }

            public sealed class NoDeconstructMatch
            {
                public void Deconstruct(MemoryHandle h, out int id) { id = 0; }
            }

            public sealed class EdgeCoverageTests
            {
                public void TestAll(
                    Memory<byte> m,
                    bool cond,
                    int n,
                    MemoryHandle? maybe,
                    DerivedDeconstructHolder? holder,
                    MemoryHandle[] arr,
                    ReadOnlySpan<MemoryHandle> span)
                {
                    using MemoryHandle h = m.Pin();
                    HandlePairStruct pair = new();

                    // Temporary copies created when passing branching expressions to `in` parameters.
                    InspectIn(maybe ?? h);                                               // FE0205 #1 & #2 (both branches)
                    InspectIn(n switch { 0 => h, _ => m.Pin() });                        // FE0205 #3
                    InspectNullableIn(holder?.Handle);                                   // FE0205 #4

                    // Parenthesized branching expressions in `is` patterns & binary patterns.
                    if ((cond ? (MemoryHandle?)h : m.Pin()) is not null and var c1) { _ = c1; } // FE0205 #5
                    if ((maybe ?? h) is var c2) { _ = c2; }                              // FE0205 #6
                    if ((n switch { 0 => h, _ => m.Pin() }) is var c3) { _ = c3; }       // FE0205 #7
                    if ((n switch { 0 => m.Pin(), _ => m.Pin() }) is var okFresh) { _ = okFresh; }
                    if (((cond ? pair : default).Handle) is var c4) { _ = c4; }          // FE0205 #8
                    if ((n switch { 0 => pair, _ => default }).Handle is var c5) { _ = c5; } // FE0205 #9

                    // Switch statement case clause and slice patterns.
                    switch (pair)
                    {
                        case { Handle: var c6 }:                                         // FE0205 #10
                            _ = c6;
                            break;
                    }

                    if (arr is [.. [var c7]]) { _ = c7; }                                // FE0205 #11
                    if (span[0..1] is var okSlice) { _ = okSlice; }

                    // Inherited Deconstruct method on derived reference type.
                    MemoryHandle d1;
                    int id1;
                    (d1, id1) = holder!;                                                 // FE0205 #12
                    _ = d1;
                    _ = id1;

                    // Multi-arity Deconstruct on existing value-type struct.
                    MemoryHandle d2;
                    int id2;
                    (d2, id2) = pair;                                                    // FE0205 #13
                    _ = d2;
                    _ = id2;
                }

                private static void InspectIn(in MemoryHandle h) => _ = h;
                private static void InspectNullableIn(in MemoryHandle? h) => _ = h;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);
        Diagnostic[] fe0205 = diagnostics.Where(d => d.Id == GuardStructCopyAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(13, fe0205.Length);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, bool allowUnsafe = false)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p)),
            MetadataReference.CreateFromFile(typeof(MustUseAttribute).Assembly.Location),
        ];

        var compilation = CSharpCompilation.Create(
            assemblyName: "GuardStructCopyTests",
            syntaxTrees: [tree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe));

        ImmutableArray<Diagnostic> compilerDiags = compilation.GetDiagnostics();
        Assert.Empty(compilerDiags.Where(d => d.Severity == DiagnosticSeverity.Error));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([new GuardStructCopyAnalyzer()]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
