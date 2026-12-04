namespace Ferrous;

/// <summary>
/// Named compile-time constants for all Ferrous Roslyn diagnostic IDs (<c>FE0001</c>–<c>FE0508</c>).
/// Use with <c>CompileAssert.Fails</c>, <c>CompileAssert.VerifySpans</c>, and
/// <c>[SuppressMessage]</c> instead of hardcoding magic diagnostic strings.
/// </summary>
public static class FerrousDiagnostics
{
    // --- Annotations (FE0001) ---

    /// <summary><c>FE0001</c>: Return value or awaited task marked <c>[MustUse]</c> was discarded.</summary>
    public const string MustUseValueDiscarded = "FE0001";

    // --- Source Generators (FE0100–FE0104) ---

    /// <summary><c>FE0100</c>: Invalid <c>[DiscriminatedUnion]</c> declaration.</summary>
    public const string InvalidDiscriminatedUnion = "FE0100";

    /// <summary><c>FE0101</c>: Invalid <c>[Newtype]</c> declaration.</summary>
    public const string InvalidNewtype = "FE0101";

    /// <summary><c>FE0102</c>: Invalid <c>[TypedBuilder]</c> declaration.</summary>
    public const string InvalidTypedBuilder = "FE0102";

    /// <summary><c>FE0103</c>: Invalid <c>[TryFromEnum]</c> declaration.</summary>
    public const string InvalidTryFromEnum = "FE0103";

    /// <summary><c>FE0104</c>: Invalid <c>[InlineVec]</c> declaration.</summary>
    public const string InvalidInlineVec = "FE0104";

    // --- Ownership & Borrowing (FE0200–FE0205) ---

    /// <summary><c>FE0200</c>: Use of moved value after consumption by <c>[Consuming]</c> or <c>[ConsumesSelf]</c>.</summary>
    public const string UseAfterMove = "FE0200";

    /// <summary><c>FE0201</c>: Value may have been moved on a conditional branch before use.</summary>
    public const string ConditionalUseAfterMove = "FE0201";

    /// <summary><c>FE0202</c>: Conflicting simultaneous mutable/immutable borrow (<c>[Borrow]</c>, <c>[BorrowMut]</c>, <c>ref</c>).</summary>
    public const string ConflictingBorrow = "FE0202";

    /// <summary><c>FE0203</c>: Borrowed value (<c>[Borrow]</c>/<c>[BorrowMut]</c>) escapes its lexical scope.</summary>
    public const string BorrowEscape = "FE0203";

    /// <summary><c>FE0204</c>: Collection mutated while a live <c>Span&lt;T&gt;</c> view or <c>foreach</c> enumerator is active.</summary>
    public const string CollectionMutatedWhileBorrowed = "FE0204";

    /// <summary><c>FE0205</c>: Copying a <c>[MustUse]</c> disposable guard struct by value.</summary>
    public const string GuardStructCopied = "FE0205";

    // --- Typestate Protocols (FE0300–FE0303) ---

    /// <summary><c>FE0300</c>: Non-initial <c>[Typestate]</c> type constructed directly instead of via a state transition.</summary>
    public const string DirectTypestateConstruction = "FE0300";

    /// <summary><c>FE0301</c>: Method returning a <c>[Typestate]</c> type is missing <c>[ConsumesSelf]</c>.</summary>
    public const string MissingConsumesSelfOnTransition = "FE0301";

    /// <summary><c>FE0302</c>: Returned <c>[Typestate]</c> transition value was discarded.</summary>
    public const string DiscardedTypestateTransition = "FE0302";

    /// <summary><c>FE0303</c>: Non-terminal <c>[Typestate]</c> local left scope without reaching a terminal state.</summary>
    public const string LeakedTypestate = "FE0303";

    // --- Pedantic & Memory/Safety Analyzers (FE0400–FE0446) ---

    /// <summary><c>FE0400</c>: Non-exhaustive <c>switch</c> on an <c>enum</c>, <c>[Closed]</c>, or C# 15 <c>closed</c> hierarchy.</summary>
    public const string NonExhaustiveSwitch = "FE0400";

    /// <summary><c>FE0401</c>: Panicking <c>.Unwrap()</c>/<c>.Expect()</c> call on <c>Result</c> or <c>Option</c>.</summary>
    public const string UnwrapUsed = "FE0401";

    /// <summary><c>FE0402</c>: <c>throw</c> statement or expression inside a <c>[NoThrow]</c> or <c>Result</c>-returning method.</summary>
    public const string ThrowInNoThrow = "FE0402";

    /// <summary><c>FE0403</c>: Capturing closure passed to <c>ScopeGuard.Defer(Action)</c> instead of stateless state-passing overload.</summary>
    public const string CapturingScopeGuardClosure = "FE0403";

    /// <summary><c>FE0404</c>: <c>default</c>, parameterless <c>new()</c>, or uninitialized array of a <c>[NoDefault]</c> struct.</summary>
    public const string DefaultValueForbidden = "FE0404";

    /// <summary><c>FE0405</c>: Unsafe lock target (<c>lock (this)</c>, <c>typeof(...)</c>, or string literal).</summary>
    public const string UnsafeLockTarget = "FE0405";

    /// <summary><c>FE0406</c>: Null-forgiving operator (<c>!</c>) bypassing nullable reference type checks.</summary>
    public const string NullForgivingOperator = "FE0406";

    /// <summary><c>FE0407</c>: <c>async void</c> method or lambda that cannot propagate exceptions.</summary>
    public const string AsyncVoid = "FE0407";

    /// <summary><c>FE0408</c>: Unawaited <c>Task</c> or <c>ValueTask</c> expression statement.</summary>
    public const string UnawaitedTask = "FE0408";

    /// <summary><c>FE0409</c>: Sync-over-async blocking (<c>.Result</c>, <c>.Wait()</c>, <c>Thread.Sleep</c>) inside an <c>async</c> method.</summary>
    public const string SyncOverAsync = "FE0409";

    /// <summary><c>FE0410</c>: Throwing BCL API called inside a <c>[NoThrow]</c> or <c>Result</c>-returning method.</summary>
    public const string ThrowingBclCallInNoThrow = "FE0410";

    /// <summary><c>FE0411</c>: Empty <c>catch</c> block swallowing exceptions.</summary>
    public const string EmptyCatchBlock = "FE0411";

    /// <summary><c>FE0412</c>: Hidden defensive copy when invoking a non-<c>readonly</c> member on a <c>readonly</c> struct.</summary>
    public const string DefensiveStructCopy = "FE0412";

    /// <summary><c>FE0413</c>: Heap allocation, boxing, or capturing closure inside a <c>[NoAlloc]</c> method.</summary>
    public const string AllocationInNoAlloc = "FE0413";

    /// <summary><c>FE0414</c>: Unchecked integer arithmetic inside a <c>[Checked]</c> scope.</summary>
    public const string UncheckedArithmetic = "FE0414";

    /// <summary><c>FE0415</c>: Potentially truncating or sign-changing explicit numeric cast.</summary>
    public const string LossyNumericCast = "FE0415";

    /// <summary><c>FE0416</c>: Direct <c>==</c>/<c>!=</c> comparison on <c>float</c>/<c>double</c> or floating-point hash key.</summary>
    public const string FloatingPointEquality = "FE0416";

    /// <summary><c>FE0417</c>: Undocumented <c>unsafe</c> block or <c>Unsafe.*</c>/<c>Marshal.*</c> call missing a <c>// SAFETY:</c> comment.</summary>
    public const string UndocumentedUnsafe = "FE0417";

    /// <summary><c>FE0418</c>: Mutation of a value marked <c>[Immutable]</c> (directly, via alias, or through a mutating helper).</summary>
    public const string ImmutableMutation = "FE0418";

    /// <summary><c>FE0419</c>: Locally created <c>IDisposable</c>, <c>IAsyncDisposable</c>, or <c>ScopeGuard</c> may leak without disposal.</summary>
    public const string ResourceLeak = "FE0419";

    /// <summary><c>FE0420</c>: Unchecked array, list, string, or <c>Span&lt;T&gt;</c> indexing/slicing inside <c>[NoThrow]</c>/<c>Result</c>.</summary>
    public const string UncheckedIndexing = "FE0420";

    /// <summary><c>FE0421</c>: Interprocedural call to a throwing helper inside a <c>[NoThrow]</c> or <c>Result</c>-returning method.</summary>
    public const string InterproceduralThrowInNoThrow = "FE0421";

    /// <summary><c>FE0422</c>: Interprocedural call to a heap-allocating helper inside a <c>[NoAlloc]</c> method.</summary>
    public const string InterproceduralAllocInNoAlloc = "FE0422";

    /// <summary><c>FE0423</c>: Oversized inline <c>[DiscriminatedUnion]</c> struct with too many payload fields.</summary>
    public const string LargeUnionVariant = "FE0423";

    /// <summary><c>FE0424</c>: Unimplemented <c>throw new NotImplementedException()</c> stub in production code.</summary>
    public const string NotImplementedStub = "FE0424";

    /// <summary><c>FE0425</c>: Needless <c>.ToList()</c>/<c>.ToArray()</c> materialization or <c>.Count() &gt; 0</c>.</summary>
    public const string NeedlessCollectionAllocation = "FE0425";

    /// <summary><c>FE0426</c>: Stray <c>Console.Write*</c> call inside a class library.</summary>
    public const string ConsoleWriteInLibrary = "FE0426";

    /// <summary><c>FE0427</c>: Unnecessary <c>.Unwrap()</c>/<c>.UnwrapErr()</c> after an <c>IsOk</c>/<c>IsSome</c>/<c>IsErr</c> check.</summary>
    public const string UnnecessaryUnwrap = "FE0427";

    /// <summary><c>FE0428</c>: Mutable collection property exposed on a <c>record</c> or <c>[Immutable]</c> type.</summary>
    public const string MutableCollectionProperty = "FE0428";

    /// <summary><c>FE0429</c>: Unchecked integer-to-<c>enum</c> cast without validation or <c>[TryFromEnum]</c>.</summary>
    public const string UncheckedEnumCast = "FE0429";

    /// <summary><c>FE0430</c>: Escaped <c>fixed</c> pointer or unbounded/loop <c>stackalloc</c>.</summary>
    public const string UnsafeStackOrPinnedMemory = "FE0430";

    /// <summary><c>FE0431</c>: Unsafe <c>Unsafe.As</c> or <c>MemoryMarshal.Cast</c> transmute across incompatible layouts.</summary>
    public const string UnsafeMemoryTransmute = "FE0431";

    /// <summary><c>FE0432</c>: Unguarded integer division or modulo by a potentially zero denominator.</summary>
    public const string UnguardedDivisionByZero = "FE0432";

    /// <summary><c>FE0433</c>: <c>GetHashCode()</c> depends on mutable fields or settable properties.</summary>
    public const string MutableHashCodeKey = "FE0433";

    /// <summary><c>FE0434</c>: Type owns locally instantiated <c>IDisposable</c> fields without disposing them.</summary>
    public const string OwnedDisposableFieldNotDisposed = "FE0434";

    /// <summary><c>FE0435</c>: Opt-in wildcard catch-all arm (<c>_ =&gt;</c> / <c>default:</c>) on an enum, closed hierarchy, or union.</summary>
    public const string WildcardMatchArm = "FE0435";

    /// <summary><c>FE0436</c>: Method or property accessor unconditionally recurses without a base case.</summary>
    public const string UnconditionalRecursion = "FE0436";

    /// <summary><c>FE0437</c>: <c>struct</c> used as a <c>Dictionary</c>/<c>HashSet</c> key without implementing <c>IEquatable&lt;T&gt;</c>.</summary>
    public const string NonEquatableStructHashKey = "FE0437";

    /// <summary><c>FE0438</c>: <c>IMemoryOwner&lt;T&gt;.Memory</c> or <c>MemoryHandle.Pointer</c> escapes its owning <c>using</c> scope.</summary>
    public const string MemoryPoolEscape = "FE0438";

    /// <summary><c>FE0439</c>: <c>ArrayPool&lt;T&gt;</c> use-after-return, double-return, leak, or unsliced <c>.AsSpan()</c>.</summary>
    public const string ArrayPoolLifecycleViolation = "FE0439";

    /// <summary><c>FE0440</c>: Breaking <c>ReadOnlyMemory&lt;T&gt;</c>/<c>ReadOnlySpan&lt;T&gt;</c> immutability via <c>MemoryMarshal</c>/<c>Unsafe</c>.</summary>
    public const string ReadOnlyMemoryMutation = "FE0440";

    /// <summary><c>FE0441</c>: Large <c>[InlineArray(N)]</c> struct passed by value instead of <c>ref</c>/<c>in</c>/<c>Span&lt;T&gt;</c>.</summary>
    public const string InlineArrayPassedByValue = "FE0441";

    /// <summary><c>FE0442</c>: Unmanaged memory (<c>NativeMemory</c>, <c>Marshal</c>, <c>GCHandle</c>) leak, double-free, or use-after-free.</summary>
    public const string UnmanagedMemorySafety = "FE0442";

    /// <summary><c>FE0443</c>: Format string or <c>ILogger</c> template placeholder/argument mismatch.</summary>
    public const string FormatStringMismatch = "FE0443";

    /// <summary><c>FE0444</c>: Culture-dependent <c>Parse</c>/<c>TryParse</c>/<c>ToString</c> without an explicit <c>IFormatProvider</c>.</summary>
    public const string CultureDependentFormatting = "FE0444";

    /// <summary><c>FE0445</c>: Ambient wall-clock read (<c>DateTime.Now</c>/<c>UtcNow</c>) instead of injected <c>TimeProvider</c>.</summary>
    public const string AmbientClockAccess = "FE0445";

    /// <summary><c>FE0446</c>: Reflection-based <c>JsonSerializer</c> call without <c>JsonTypeInfo&lt;T&gt;</c> or <c>JsonSerializerContext</c>.</summary>
    public const string ReflectionJsonSerialization = "FE0446";

    // --- Concurrency Analyzers (FE0500–FE0508) ---

    /// <summary><c>FE0500</c>: Thread-confined (<c>!Send</c>) value or unsynchronized mutable local captured across a thread boundary.</summary>
    public const string ThreadConfinedCapture = "FE0500";

    /// <summary><c>FE0501</c>: Unsynchronized mutable <c>static</c> field or property.</summary>
    public const string MutableStaticState = "FE0501";

    /// <summary><c>FE0502</c>: Synchronous lock held across an <c>await</c> point (including helper acquisitions).</summary>
    public const string LockHeldAcrossAwait = "FE0502";

    /// <summary><c>FE0503</c>: Detached <c>Task.Run</c> inside a scope with an active <c>TaskScope</c>.</summary>
    public const string DetachedTaskInScope = "FE0503";

    /// <summary><c>FE0504</c>: <c>using</c> resource disposed before an unawaited returned <c>Task</c> completes.</summary>
    public const string DisposedBeforeAwait = "FE0504";

    /// <summary><c>FE0505</c>: Static lock-order inversion cycle (potential deadlock), including across helper calls.</summary>
    public const string LockOrderDeadlock = "FE0505";

    /// <summary><c>FE0506</c>: In-scope <c>CancellationToken</c> not propagated to a cancellable async call.</summary>
    public const string MissingCancellationPropagation = "FE0506";

    /// <summary><c>FE0507</c>: <c>ValueTask</c> double-await, reuse after <c>AsTask()</c>, field storage, or unguarded <c>.Result</c>.</summary>
    public const string ValueTaskSafetyViolation = "FE0507";

    /// <summary><c>FE0508</c>: Infinite <c>async</c> loop (<c>while (true)</c>/<c>for (;;)</c>) ignoring an in-scope <c>CancellationToken</c>.</summary>
    public const string UncancellableAsyncLoop = "FE0508";
}
