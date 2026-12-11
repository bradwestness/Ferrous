using System.Collections.Immutable;
using System.Globalization;
using Ferrous.Testing;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class FalsePositiveHardeningTests
{
    [Fact]
    public void FE0437_NamedAndNestedValueTuplesAreClean_TupleWithNonEquatableStructFlagsElement()
    {
        const string code = """
            using System;
            using System.Collections.Concurrent;
            using System.Collections.Generic;

            public struct NonEquatableKey { public int X; }

            public static class Demo
            {
                public static readonly ConcurrentDictionary<(Type Type, string Members), int> Named = new();
                public static readonly Dictionary<(int, int), string> Unnamed = new();
                public static readonly HashSet<((Type Type, string Name) Outer, int Kind)> Nested = new();
                public static readonly Dictionary<(int Id, NonEquatableKey Key), string> BadTuple = [|new()|];
            }
            """;

        CompileResult result = CompileAssert.VerifySpans(code, FerrousDiagnostics.NonEquatableStructHashKey);
        Diagnostic diag = Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.NonEquatableStructHashKey);
        Assert.Contains("NonEquatableKey", diag.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void FE0415_SafeAndIntentionalNumericCastsAreClean_UnsafeCastsStillReport()
    {
        const string code = """
            using System;
            using System.Numerics;

            public static class Demo
            {
                public static long UncheckedExpr(ulong hash) => unchecked((long)hash);
                public static long UncheckedStmt(ulong hash) { unchecked { return (long)hash; } }
                public static string Bounds(string[] names, int index)
                    => (uint)index < (uint)names.Length ? names[index] : "x";
                public static int Pop(int mask) => BitOperations.PopCount((uint)mask);
                public static long MinCap(ulong primary, ulong replay)
                    => primary > replay ? (long)Math.Min(primary - replay, long.MaxValue) : 0;
                public static int ModBounded(long version) => (int)(((version % 4) + 4) % 4) + 1;
                public static int ByteMasked(long v) => (int)(v & 0xFF);
                public static byte Clamped(int v) => (byte)Math.Clamp(v, 0, 200);
                public static uint NonNegative(int v) => (uint)Math.Max(v, 0);

                // Still genuinely lossy / sign-changing:
                public static int UnsafeTruncate(long v) => [|(int)v|];
                public static uint UnsafeSign(int v) => [|(uint)v|];
                public static long UnsafeDiff(ulong a, ulong b) => [|(long)(a - b)|];
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.LossyNumericCast);
    }

    [Fact]
    public void FE0446_SilentWithoutAotProperties_FiresWhenPublishAotOrFerrousPedanticEnabled()
    {
        const string cleanWithoutAot = """
            using System.Text.Json;
            public static class Demo
            {
                public static JsonElement Prim(string s) => JsonSerializer.SerializeToElement(s);
                public static JsonElement Prim2(int i) => JsonSerializer.SerializeToElement(i);
            }
            """;

        CompileAssert.VerifySpans(cleanWithoutAot, FerrousDiagnostics.ReflectionJsonSerialization);

        const string flaggedWithAot = """
            using System.Text.Json;
            public static class Demo
            {
                public static JsonElement Prim(string s) => [|JsonSerializer.SerializeToElement(s)|];
            }
            """;

        var publishAot = new CompileAssertOptions
        {
            GlobalAnalyzerConfigOptions = ImmutableDictionary<string, string>.Empty
                .Add("build_property.PublishAot", "true"),
        };
        CompileAssert.VerifySpans(flaggedWithAot, FerrousDiagnostics.ReflectionJsonSerialization, publishAot);

        var pedantic = new CompileAssertOptions
        {
            GlobalAnalyzerConfigOptions = ImmutableDictionary<string, string>.Empty
                .Add("build_property.FerrousPedantic", "true"),
        };
        CompileAssert.VerifySpans(flaggedWithAot, FerrousDiagnostics.ReflectionJsonSerialization, pedantic);
    }

    [Fact]
    public void FE0428_SkipsPrivateAndFileRecordsAndByteArraysByDefault_OptInFlagsByteArrays()
    {
        const string code = """
            using System.Collections.Generic;

            public sealed record PublicDto(List<string> [|Items|], byte[] Data, char[] Chars);

            public static class Host
            {
                private sealed record PrivateModel(List<string> Items, Dictionary<string, int> Map);

                private sealed class PrivateContainer
                {
                    public sealed record NestedInPrivate(List<int> Values);
                }
            }

            file sealed record FileModel(List<string> Items);
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.MutableCollectionProperty);

        const string byteArrayCode = """
            public sealed record BlobDto(byte[] [|Data|]);
            """;

        var includeBytes = new CompileAssertOptions
        {
            GlobalAnalyzerConfigOptions = ImmutableDictionary<string, string>.Empty
                .Add("dotnet_diagnostic.FE0428.include_byte_arrays", "true"),
        };
        CompileAssert.VerifySpans(byteArrayCode, FerrousDiagnostics.MutableCollectionProperty, includeBytes);
    }

    [Fact]
    public void FE0406_ExemptsExpressionTrees_AndSuggestsMaybeNullWhenForTryOutSentinels()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Linq.Expressions;

            public sealed class Doc { public Inner? Origin { get; set; } }
            public sealed class Inner { public string[] Codes { get; set; } = []; }

            public static class Demo
            {
                public static void Select<T, TV>(Expression<Func<T, TV>> selector) { }
                public static void UseExpr() => Select<Doc, string[]>(d => d.Origin!.Codes);

                public static bool TryStep(Dictionary<string, object> levels, string? key, out object next)
                {
                    if (key is null) { next = [|null!|]; return false; }
                    return levels.TryGetValue(key, out [|next!|]);
                }

                public static string NormalBang(string? s) => [|s!|];
            }
            """;

        CompileResult result = CompileAssert.VerifySpans(code, FerrousDiagnostics.NullForgivingOperator);
        Diagnostic[] fe0406 = result.Diagnostics
            .Where(static d => d.Id == FerrousDiagnostics.NullForgivingOperator)
            .OrderBy(static d => d.Location.SourceSpan.Start)
            .ToArray();

        Assert.Equal(3, fe0406.Length);
        Assert.Contains("MaybeNullWhen(false)", fe0406[0].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("MaybeNullWhen(false)", fe0406[1].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("Option<T>", fe0406[2].GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void FE0411_ExemptsFilteredCancellationAndFallthroughThrow_AndSupportsAllowCommented()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            public static class Demo
            {
                public static async Task Cancel(Func<Task> work, CancellationToken ct)
                {
                    try { await work(); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // normal shutdown
                    }
                }

                public static int FallThrough(string text)
                {
                    try { return int.Parse(text, System.Globalization.CultureInfo.InvariantCulture); }
                    catch (FormatException)
                    {
                        // fall through to shared error
                    }
                    throw new ArgumentException("bad " + text);
                }

                public static int NestedIfFallThrough(string text, bool isIso)
                {
                    if (isIso)
                    {
                        try { return int.Parse(text, System.Globalization.CultureInfo.InvariantCulture); }
                        catch (FormatException)
                        {
                            // fall through out of if to shared error
                        }
                    }

                    throw new ArgumentException("bad " + text);
                }

                public static void RealSwallow(Action work)
                {
                    try { work(); }
                    [|catch (InvalidOperationException)
                    {
                        // swallowed
                    }|]
                }
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.EmptyCatchBlock);

        const string commentedClean = """
            using System;
            public static class Demo
            {
                public static void Commented(Action work)
                {
                    try { work(); }
                    catch (InvalidOperationException)
                    {
                        // intentionally ignored
                    }
                }
            }
            """;

        var allowCommented = new CompileAssertOptions
        {
            GlobalAnalyzerConfigOptions = ImmutableDictionary<string, string>.Empty
                .Add("dotnet_diagnostic.FE0411.allow_commented", "true"),
        };
        CompileAssert.VerifySpans(commentedClean, FerrousDiagnostics.EmptyCatchBlock, allowCommented);
    }

    [Fact]
    public void FE0419_SkipsInCompilationNoopDisposeTypes_StillFlagsRealResourceOwners()
    {
        const string code = """
            using System;
            using System.Threading;

            public sealed class NoopProvider : IDisposable
            {
                public void Dispose() { /* nothing to release */ }
            }

            public sealed class RealOwner : IDisposable
            {
                private readonly CancellationTokenSource _cts = new();
                public void Dispose() => _cts.Dispose();
            }

            public static class Demo
            {
                public static int UseNoop()
                {
                    var p = new NoopProvider();
                    return p.GetHashCode();
                }

                public static int LeakReal()
                {
                    var [|r = new RealOwner()|];
                    return r.GetHashCode();
                }
            }
            """;

        CompileAssert.VerifySpans(code, FerrousDiagnostics.ResourceLeak);
    }

    [Fact]
    public void FE0400_SubtractsDominatingEarlyExitEnumGuards()
    {
        const string partialCode = """
            public enum Reason { Resolved, NotDeclared, Malformed, BadKey, Mismatch }

            public static class Demo
            {
                public static string? Check(Reason r)
                {
                    if (r == Reason.NotDeclared || r == Reason.Malformed)
                    {
                        return null;
                    }

                    [|switch (r)
                    {
                        case Reason.BadKey: return "bad";
                        case Reason.Mismatch: return "mismatch";
                    }|]

                    return "ok";
                }

                public static string? CompleteAfterGuard(Reason r)
                {
                    if (r is Reason.NotDeclared or Reason.Malformed)
                    {
                        return null;
                    }

                    switch (r)
                    {
                        case Reason.BadKey: return "bad";
                        case Reason.Mismatch: return "mismatch";
                        case Reason.Resolved: return "ok";
                    }

                    return null;
                }
            }
            """;

        CompileResult result = CompileAssert.VerifySpans(partialCode, FerrousDiagnostics.NonExhaustiveSwitch);
        Diagnostic diag = Assert.Single(result.Diagnostics, static d => d.Id == FerrousDiagnostics.NonExhaustiveSwitch);
        string msg = diag.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("'Resolved'", msg, StringComparison.Ordinal);
        Assert.DoesNotContain("'NotDeclared'", msg, StringComparison.Ordinal);
        Assert.DoesNotContain("'Malformed'", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void FE0445_PollingDeadlineSuggestsTimestamp()
    {
        const string code = """
            using System;
            public static class Demo
            {
                public static bool CheckDeadline()
                {
                    DateTime deadline = [|DateTime.UtcNow|].AddSeconds(30);
                    return [|DateTime.UtcNow|] < deadline;
                }
            }
            """;

        CompileResult result = CompileAssert.VerifySpans(code, FerrousDiagnostics.AmbientClockAccess);
        foreach (Diagnostic diag in result.Diagnostics.Where(static d => d.Id == FerrousDiagnostics.AmbientClockAccess))
        {
            Assert.Contains("GetTimestamp()", diag.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AuditRegressions_FE0437NullableKey_FE0415FloatClamp_FE0400ReassignmentAndAliasing_FE0406QuerySyntax()
    {
        // #7: Nullable<T> hash keys should not false-positive FE0437
        const string nullableKey = """
            using System.Collections.Generic;
            public static class Demo
            {
                public static readonly Dictionary<int?, string> A = new();
                public static readonly Dictionary<(int?, string), int> B = new();
            }
            """;
        CompileAssert.VerifySpans(nullableKey, FerrousDiagnostics.NonEquatableStructHashKey);

        // #3 & #13: (byte)Math.Clamp(doubleVal, 0, 255) and local function inside unchecked must still report FE0415
        const string floatClampAndLocalFn = """
            using System;
            public static class Demo
            {
                public static byte BadFloatClamp(double d) => [|(byte)Math.Clamp(d, 0, 255)|];
                public static byte BadLocalFn(int x)
                {
                    unchecked
                    {
                        byte Local(int v) => [|(byte)v|];
                        return Local(x);
                    }
                }
            }
            """;
        CompileAssert.VerifySpans(floatClampAndLocalFn, FerrousDiagnostics.LossyNumericCast);

        // #4: Reassignment after guard and non-keyable receiver aliasing must still report FE0400
        const string guardReassignAndAlias = """
            public enum Color { Red, Green, Blue }
            public sealed class Box { public Color Status { get; set; } }
            public static class Demo
            {
                public static Color Next() => Color.Red;
                public static Box GetBox(int id) => new();

                public static int Reassigned(Color c)
                {
                    if (c == Color.Red) return 0;
                    c = Next();
                    return [|c switch { Color.Green => 1, Color.Blue => 2 }|];
                }

                public static int Aliased()
                {
                    if (GetBox(1).Status == Color.Red) return 0;
                    [|switch (GetBox(2).Status)
                    {
                        case Color.Green: return 1;
                        case Color.Blue: return 2;
                    }|]
                    return 3;
                }
            }
            """;
        CompileAssert.VerifySpans(guardReassignAndAlias, FerrousDiagnostics.NonExhaustiveSwitch);

        // #12: LINQ query syntax over IQueryable<T> should not report FE0406
        const string queryableBang = """
            using System.Linq;
            public sealed class User { public string? Name { get; set; } }
            public static class Demo
            {
                public static IQueryable<User> Filter(IQueryable<User> users) =>
                    from u in users
                    where u.Name!.StartsWith("A")
                    select u;
            }
            """;
        var queryableOpts = new CompileAssertOptions
        {
            AdditionalReferences = [MetadataReference.CreateFromFile(typeof(Queryable).Assembly.Location)],
        };
        CompileAssert.VerifySpans(queryableBang, FerrousDiagnostics.NullForgivingOperator, queryableOpts);
    }

    [Fact]
    public void CoverageHardening_NoopDisposeChecker_LossyCastHelper_And_DominatingGuards()
    {
        // NoopDisposeChecker: DbDataReader stub, explicit IAsyncDisposable, DIM IDisposable, external base subclass
        const string disposeCases = """
            using System;
            using System.Collections;
            using System.Data.Common;
            using System.IO;
            using System.Threading.Tasks;

            public sealed class NoopReader : DbDataReader
            {
                public override object this[int ordinal] => 0;
                public override object this[string name] => 0;
                public override int Depth => 0;
                public override int FieldCount => 0;
                public override bool HasRows => false;
                public override bool IsClosed => true;
                public override int RecordsAffected => 0;
                public override bool GetBoolean(int ordinal) => false;
                public override byte GetByte(int ordinal) => 0;
                public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
                public override char GetChar(int ordinal) => '\0';
                public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
                public override string GetDataTypeName(int ordinal) => "";
                public override DateTime GetDateTime(int ordinal) => default;
                public override decimal GetDecimal(int ordinal) => 0;
                public override double GetDouble(int ordinal) => 0;
                public override IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
                public override Type GetFieldType(int ordinal) => typeof(object);
                public override float GetFloat(int ordinal) => 0;
                public override Guid GetGuid(int ordinal) => default;
                public override short GetInt16(int ordinal) => 0;
                public override int GetInt32(int ordinal) => 0;
                public override long GetInt64(int ordinal) => 0;
                public override string GetName(int ordinal) => "";
                public override int GetOrdinal(string name) => 0;
                public override string GetString(int ordinal) => "";
                public override object GetValue(int ordinal) => 0;
                public override int GetValues(object[] values) => 0;
                public override bool IsDBNull(int ordinal) => true;
                public override bool NextResult() => false;
                public override bool Read() => false;
            }

            public sealed class ClosingReader : DbDataReader
            {
                private int _closed;
                public override void Close() { _closed = 1; }
                public override object this[int ordinal] => _closed;
                public override object this[string name] => 0;
                public override int Depth => 0;
                public override int FieldCount => 0;
                public override bool HasRows => false;
                public override bool IsClosed => true;
                public override int RecordsAffected => 0;
                public override bool GetBoolean(int ordinal) => false;
                public override byte GetByte(int ordinal) => 0;
                public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
                public override char GetChar(int ordinal) => '\0';
                public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
                public override string GetDataTypeName(int ordinal) => "";
                public override DateTime GetDateTime(int ordinal) => default;
                public override decimal GetDecimal(int ordinal) => 0;
                public override double GetDouble(int ordinal) => 0;
                public override IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
                public override Type GetFieldType(int ordinal) => typeof(object);
                public override float GetFloat(int ordinal) => 0;
                public override Guid GetGuid(int ordinal) => default;
                public override short GetInt16(int ordinal) => 0;
                public override int GetInt32(int ordinal) => 0;
                public override long GetInt64(int ordinal) => 0;
                public override string GetName(int ordinal) => "";
                public override int GetOrdinal(string name) => 0;
                public override string GetString(int ordinal) => "";
                public override object GetValue(int ordinal) => 0;
                public override int GetValues(object[] values) => 0;
                public override bool IsDBNull(int ordinal) => true;
                public override bool NextResult() => false;
                public override bool Read() => false;
            }

            public sealed class ExplicitAsyncNoop : IAsyncDisposable
            {
                ValueTask IAsyncDisposable.DisposeAsync() => ValueTask.CompletedTask;
            }

            public sealed class BlockAsyncNoop : IAsyncDisposable
            {
                public ValueTask DisposeAsync()
                {
                    return default;
                }
            }

            public interface IDimDisposable : IDisposable
            {
                void IDisposable.Dispose() { _ = GetHashCode(); }
            }

            public sealed class DimImpl : IDimDisposable { }
            public sealed class DerivedStream : MemoryStream { }

            public static class Demo
            {
                public static int UseAll()
                {
                    var r1 = new NoopReader();
                    var [|r2 = new ClosingReader()|];
                    var a1 = new ExplicitAsyncNoop();
                    var a2 = new BlockAsyncNoop();
                    var [|d1 = new DimImpl()|];
                    var [|s1 = new DerivedStream()|];
                    return r1.Depth + r2.Depth + a1.GetHashCode() + a2.GetHashCode() + d1.GetHashCode() + (int)s1.Length;
                }
            }
            """;
        CompileAssert.VerifySpans(disposeCases, FerrousDiagnostics.ResourceLeak);

        // LossyCastHelper: constant bounds checks, LHS mask, sbyte/short/ushort/ulong, checked context, bounded sub
        const string castCases = """
            using System;
            public static class Demo
            {
                public static bool ConstBound(int i) => (uint)i < 16u;
                public static sbyte LhsMaskSByte(long v) => (sbyte)(0x7F & v);
                public static short LhsMaskShort(long v) => (short)(0x7F & v);
                public static ushort LhsMaskUShort(long v) => (ushort)(0x7F & v);
                public static ulong LhsMaskULong(long v) => (ulong)(0x7F & v);
                public static int BoundedSub(long v) => (int)((v % 10) - (v % 5));
                public static int OverflowAdd(long a, long b) => [|(int)(a + b)|];
                public static int CheckedStmt(long v) { checked { return (int)v; } }
                public static byte GenericClamp(int v) => (byte)int.Clamp(v, 0, 100);
            }
            """;
        CompileAssert.VerifySpans(castCases, FerrousDiagnostics.LossyNumericCast);
    }

    [Fact]
    public void CosmosSweep_OutIntPtrOwnershipTransfer_AndConcurrentDictTryAddLoserDispose()
    {
        // FE0442: transferring allocated IntPtr to `out` parameter with catch cleanup must not warn,
        // while leaking without transfer still warns.
        const string unmanagedCases = """
            using System;
            using System.Runtime.InteropServices;

            public static class UnmanagedDemo
            {
                public static void GoodTransferViaOut(int len, out IntPtr bytes)
                {
                    IntPtr nativeBytes = IntPtr.Zero;
                    try
                    {
                        nativeBytes = Marshal.AllocCoTaskMem(len);
                        bytes = nativeBytes;
                    }
                    catch
                    {
                        if (nativeBytes != IntPtr.Zero)
                        {
                            Marshal.FreeCoTaskMem(nativeBytes);
                        }

                        bytes = IntPtr.Zero;
                        throw;
                    }
                }

                public static void BadLeakWithoutOutTransfer(int len)
                {
                    IntPtr [|nativeBytes = Marshal.AllocCoTaskMem(len)|];
                    _ = nativeBytes;
                }
            }
            """;
        CompileAssert.VerifySpans(unmanagedCases, FerrousDiagnostics.UnmanagedMemorySafety);

        // FE0419: ConcurrentDictionary.TryAdd transfers ownership on the true branch;
        // disposing on the false branch produces 0 leaks, while forgetting Dispose on the false branch still reports FE0419.
        const string tryAddCases = """
            using System.Collections.Concurrent;
            using System.Threading;

            public sealed class LimiterCache
            {
                private readonly ConcurrentDictionary<string, SemaphoreSlim> _limiters = new();

                public SemaphoreSlim GoodTryAddWithLoserDispose(string key)
                {
                    var newLimiter = new SemaphoreSlim(1, 1);
                    if (!_limiters.TryAdd(key, newLimiter))
                    {
                        newLimiter.Dispose();
                    }

                    return _limiters[key];
                }

                public SemaphoreSlim BadTryAddMissingLoserDispose(string key)
                {
                    var [|leakedLimiter = new SemaphoreSlim(1, 1)|];
                    _ = _limiters.TryAdd(key, leakedLimiter);
                    return _limiters[key];
                }
            }
            """;
        CompileAssert.VerifySpans(tryAddCases, FerrousDiagnostics.ResourceLeak);
    }

    [Fact]
    public void ConfluentSdkSweep_FE0419_HttpResponseRetryOverwrite_And_FE0442_GcHandleToIntPtr()
    {
        // FE0419: HttpClient.SendAsync response leaked across retry-loop overwrite vs properly disposed with ?.Dispose() or null-guarded Dispose().
        const string httpCases = """
            using System.Net.Http;
            using System.Threading.Tasks;

            public sealed class RetryClient
            {
                public static async Task<HttpResponseMessage?> BadRetryLeakAsync(HttpClient client)
                {
                    HttpResponseMessage? response = null;
                    for (int i = 0; i < 3; i++)
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
                        [|response|] = await client.SendAsync(req).ConfigureAwait(false);
                        if (response.IsSuccessStatusCode)
                        {
                            return response;
                        }
                    }

                    return response;
                }

                public static async Task<HttpResponseMessage?> GoodRetryConditionalDisposeAsync(HttpClient client)
                {
                    HttpResponseMessage? response = null;
                    for (int i = 0; i < 3; i++)
                    {
                        response?.Dispose();
                        using var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
                        response = await client.SendAsync(req).ConfigureAwait(false);
                        if (response.IsSuccessStatusCode)
                        {
                            return response;
                        }
                    }

                    return response;
                }

                public static async Task<HttpResponseMessage?> GoodRetryNullCheckDisposeAsync(HttpClient client)
                {
                    HttpResponseMessage? response = null;
                    for (int i = 0; i < 3; i++)
                    {
                        if (response != null)
                        {
                            response.Dispose();
                        }

                        using var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
                        response = await client.SendAsync(req).ConfigureAwait(false);
                        if (response.IsSuccessStatusCode)
                        {
                            return response;
                        }
                    }

                    return response;
                }
            }
            """;
        CompileAssert.VerifySpans(httpCases, FerrousDiagnostics.ResourceLeak);

        // FE0442: GCHandle.ToIntPtr transfers handle ownership to native callbacks (no false positive),
        // while pinned GCHandle.Alloc + AddrOfPinnedObject without finally-Free still reports FE0442.
        const string gcHandleCases = """
            using System;
            using System.Runtime.InteropServices;

            public sealed class NativeInterop
            {
                private static void SubmitCallback(IntPtr opaque) { }

                public static void GoodToIntPtrTransfer(object state)
                {
                    var gch = GCHandle.Alloc(state);
                    SubmitCallback(GCHandle.ToIntPtr(gch));
                }

                public static IntPtr BadPinnedLeak(byte[] data, bool fail)
                {
                    GCHandle [|pinned = GCHandle.Alloc(data, GCHandleType.Pinned)|];
                    IntPtr ptr = pinned.AddrOfPinnedObject();
                    if (fail)
                    {
                        return IntPtr.Zero;
                    }

                    pinned.Free();
                    return ptr;
                }
            }
            """;
        CompileAssert.VerifySpans(gcHandleCases, FerrousDiagnostics.UnmanagedMemorySafety);
    }

    [Fact]
    public void ServiceBusSweep_FE0419_InterproceduralHelperStoresInFieldCollection()
    {
        const string source = """
            using System.Collections.Concurrent;
            using System.Threading;

            public sealed class LinkTracker
            {
                private ConcurrentDictionary<string, Timer> ActiveLinks { get; } = new();

                private void StartTracking(string key, Timer timer)
                {
                    ActiveLinks.TryAdd(key, timer);
                }

                private void InspectOnly(Timer timer)
                {
                    _ = timer.ToString();
                }

                public void GoodStoredViaHelper(string key)
                {
                    var timer = new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite);
                    StartTracking(key, timer);
                }

                public void BadInspectedOnly()
                {
                    var [|leaked = new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite)|];
                    InspectOnly(leaked);
                }
            }
            """;
        CompileAssert.VerifySpans(source, FerrousDiagnostics.ResourceLeak);
    }

    [Fact]
    public void NpgsqlSweep_FE0419_FinallyDisposeOnEarlyReturnAndAliasedCollectionAdd()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.IO;

            public sealed class Holder
            {
                public List<MemoryStream> Columns { get; } = new();
            }

            public sealed class Repro
            {
                public static bool GoodEarlyReturnDisposedInFinally(bool fail)
                {
                    var ms = new MemoryStream();
                    try
                    {
                        if (fail)
                            return false;
                        ms.WriteByte(1);
                        return true;
                    }
                    finally
                    {
                        ms?.Dispose();
                    }
                }

                public static void GoodAliasedExternalCollection(Holder holder)
                {
                    var cols = holder.Columns;
                    var item = new MemoryStream();
                    cols.Add(item);
                }

                public static void BadLocalCollectionStillLeaks()
                {
                    var localList = new List<MemoryStream>();
                    var [|leaked = new MemoryStream()|];
                    localList.Add(leaked);
                }
            }
            """;
        CompileAssert.VerifySpans(source, FerrousDiagnostics.ResourceLeak);
    }

    [Fact]
    public void RedisSweep_FE0442_MemoryHandleOwnershipTransfer()
    {
        const string source = """
            using System;
            using System.Buffers;
            using System.Runtime.InteropServices;

            public sealed class PinnedBuffer : IPinnable
            {
                private readonly byte[] _buffer = new byte[16];

                public unsafe MemoryHandle Pin(int elementIndex)
                {
                    var handle = GCHandle.Alloc(_buffer, GCHandleType.Pinned);
                    return new MemoryHandle(IntPtr.Zero.ToPointer(), handle, this);
                }

                public unsafe MemoryHandle BadFreedHandlePassedToMemoryHandle()
                {
                    var handle = GCHandle.Alloc(_buffer, GCHandleType.Pinned);
                    handle.Free();
                    return new MemoryHandle(null, [|handle|], this);
                }

                public void BadUnwrappedPinnedHandleStillLeaks()
                {
                    GCHandle [|leaked = GCHandle.Alloc(_buffer, GCHandleType.Pinned)|];
                    _ = leaked.AddrOfPinnedObject();
                }

                public void Unpin() { }
            }
            """;
        CompileAssert.VerifySpans(source, FerrousDiagnostics.UnmanagedMemorySafety, new CompileAssertOptions { AllowUnsafe = true });
    }

    [Fact]
    public void SqlClientSweep_FE0439_AsSpanClearAndFillExempt_WhileReadStillReports()
    {
        const string source = """
            using System;
            using System.Buffers;

            public sealed class BufferUser
            {
                public void GoodClearAndFill(int length)
                {
                    byte[] array = ArrayPool<byte>.Shared.Rent(length);
                    try
                    {
                        array.AsSpan().Clear();
                        array.AsSpan().Fill(0);
                        array.AsMemory().Span.Clear();
                        array.AsSpan(0, length).Fill(1);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(array);
                    }
                }

                public int BadUnslicedReadStillReports(int length)
                {
                    byte[] array = ArrayPool<byte>.Shared.Rent(length);
                    try
                    {
                        return [|array.AsSpan()|].Length;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(array);
                    }
                }
            }
            """;
        CompileAssert.VerifySpans(source, FerrousDiagnostics.ArrayPoolLifecycleViolation);
    }

    [Fact]
    public void SqlClientSweep_FE0408_InterlockedCompareExchangeAndExchangeExempt_WhileRealTaskStillReports()
    {
        const string source = """
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class TaskSlot
            {
                private Task? _current;

                public void GoodSwap(Task next)
                {
                    Interlocked.CompareExchange(ref _current, null, next);
                    Interlocked.Exchange(ref _current, next);
                }

                public void BadUnawaitedStillReports()
                {
                    [|Task.Delay(1);|]
                }
            }
            """;
        CompileAssert.VerifySpans(source, FerrousDiagnostics.UnawaitedTask);
    }
}
