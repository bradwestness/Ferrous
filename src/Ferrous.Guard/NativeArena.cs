using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Ferrous.Guard;

/// <summary>
/// A fixed-capacity, off-heap generational bump allocator backed by a single
/// <see cref="NativeMemory.AlignedAlloc(nuint, nuint)"/> block that the GC never scans.
/// </summary>
/// <remarks>
/// <para>
/// Allocations bump an offset in O(1) and return generational handles (<see cref="ArenaRef{T}"/> or
/// <see cref="ArenaSlice"/>). Calling <see cref="Reset"/> frees all allocations in O(1) and bumps
/// <see cref="Generation"/>, invalidating every previously minted handle so stale reads fail fast
/// instead of accessing recycled memory.
/// </para>
/// <para>
/// <see cref="NativeArena"/> is <see cref="ThreadConfinedAttribute"/> for lock-free single-writer speed;
/// wrap it in a synchronization primitive such as <c>Mutex&lt;NativeArena&gt;</c> when sharing across threads.
/// </para>
/// </remarks>
[ThreadConfined]
public sealed class NativeArena : IDisposable
{
    /// <summary>Default base alignment in bytes (64-byte cache line).</summary>
    public const int DefaultAlignment = 64;

    private static ulong _nextArenaId;

    private readonly ulong _arenaId;
    private nint _basePtr;
    private readonly nuint _capacity;
    private readonly nuint _baseAlignment;
    private nuint _offset;
    private ulong _generation = 1;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="NativeArena"/> with the specified byte <paramref name="capacity"/>
    /// and power-of-two <paramref name="alignment"/>.
    /// </summary>
    /// <param name="capacity">Total byte capacity of the off-heap block (must be greater than 0).</param>
    /// <param name="alignment">Base memory alignment in bytes (must be a power of two; defaults to 64).</param>
    public NativeArena(int capacity, int alignment = DefaultAlignment)
        : this(ValidatePositiveInt(capacity, nameof(capacity)), ValidateAlignment(alignment))
    {
    }

    /// <summary>
    /// Initializes a new <see cref="NativeArena"/> with the specified <see cref="nuint"/> byte
    /// <paramref name="capacity"/> and power-of-two <paramref name="alignment"/>.
    /// </summary>
    /// <param name="capacity">Total byte capacity of the off-heap block (must be greater than 0).</param>
    /// <param name="alignment">Base memory alignment in bytes (must be a power of two; defaults to 64).</param>
    public NativeArena(nuint capacity, nuint alignment = DefaultAlignment)
    {
        if (capacity == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Arena capacity must be greater than zero.");
        }

        if (alignment == 0 || !BitOperations.IsPow2(alignment))
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be a positive power of two.");
        }

        _arenaId = Interlocked.Increment(ref _nextArenaId);
        _capacity = capacity;
        _baseAlignment = alignment;

        // SAFETY: capacity > 0 and alignment is a positive power of two; pointer is owned by this arena and freed in Dispose().
        unsafe
        {
            _basePtr = (nint)NativeMemory.AlignedAlloc(capacity, alignment);
        }
    }

    /// <summary>Gets the process-unique identifier for this arena instance.</summary>
    public ulong ArenaId => _arenaId;

    /// <summary>Gets the total byte capacity of this arena.</summary>
    public nuint Capacity => _capacity;

    /// <summary>Gets the base alignment in bytes of this arena.</summary>
    public nuint Alignment => _baseAlignment;

    /// <summary>Gets the number of bytes currently allocated from this arena.</summary>
    public nuint BytesUsed => _offset;

    /// <summary>Gets the number of unallocated bytes remaining in this arena.</summary>
    public nuint BytesRemaining => _disposed ? 0 : _capacity - _offset;

    /// <summary>Gets the current generation counter (incremented on every <see cref="Reset"/> and <see cref="Dispose"/>).</summary>
    public ulong Generation => _generation;

    /// <summary>Gets a value indicating whether this arena has been disposed.</summary>
    public bool IsDisposed => _disposed;

    /// <summary>
    /// Allocates zero-initialized space for an unmanaged value of type <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The unmanaged type to allocate.</typeparam>
    /// <returns>A generational <see cref="ArenaRef{T}"/> handle to the allocated storage.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the arena does not have enough remaining space.</exception>
    public ArenaRef<T> Allocate<T>()
        where T : unmanaged
    {
        if (!TryAllocate<T>(out ArenaRef<T> handle))
        {
            throw new InvalidOperationException($"NativeArena exhausted: cannot allocate {typeof(T).Name} ({BytesRemaining} bytes remaining).");
        }

        return handle;
    }

    /// <summary>
    /// Allocates space for <typeparamref name="T"/> and initializes it with <paramref name="value"/>.
    /// </summary>
    /// <typeparam name="T">The unmanaged type to allocate.</typeparam>
    /// <param name="value">The initial value to store in the arena.</param>
    /// <returns>A generational <see cref="ArenaRef{T}"/> handle to the initialized value.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the arena does not have enough remaining space.</exception>
    public ArenaRef<T> Allocate<T>(T value)
        where T : unmanaged
    {
        if (!TryAllocate(value, out ArenaRef<T> handle))
        {
            throw new InvalidOperationException($"NativeArena exhausted: cannot allocate {typeof(T).Name} ({BytesRemaining} bytes remaining).");
        }

        return handle;
    }

    /// <summary>
    /// Attempts to allocate zero-initialized space for <typeparamref name="T"/> without throwing on exhaustion.
    /// </summary>
    /// <typeparam name="T">The unmanaged type to allocate.</typeparam>
    /// <param name="handle">When this method returns <see langword="true"/>, the allocated handle; otherwise <see langword="default"/>.</param>
    /// <returns><see langword="true"/> if space was available; otherwise <see langword="false"/>.</returns>
    public bool TryAllocate<T>(out ArenaRef<T> handle)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // SAFETY: SizeOf<T> and AlignOf<T> are pure layout queries for unmanaged T.
        nuint size = checked((nuint)Unsafe.SizeOf<T>());
        nuint align = AlignOf<T>();
        if (align > _baseAlignment)
        {
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' requires {align}-byte alignment, which exceeds the arena's base alignment ({_baseAlignment}).");
        }

        if (!TryReserve(size, align, out nuint offset))
        {
            handle = default;
            return false;
        }

        // SAFETY: Explicitly zeroes all sizeof(T) bytes (including inter-field and tail padding) within [_basePtr, _basePtr + _capacity).
        unsafe
        {
            NativeMemory.Clear((byte*)_basePtr + offset, size);
        }

        handle = new ArenaRef<T>(_arenaId, _generation, offset);
        return true;
    }

    /// <summary>
    /// Attempts to allocate space for <typeparamref name="T"/> initialized with <paramref name="value"/>.
    /// </summary>
    /// <typeparam name="T">The unmanaged type to allocate.</typeparam>
    /// <param name="value">The initial value to store.</param>
    /// <param name="handle">When this method returns <see langword="true"/>, the allocated handle; otherwise <see langword="default"/>.</param>
    /// <returns><see langword="true"/> if space was available; otherwise <see langword="false"/>.</returns>
    public bool TryAllocate<T>(T value, out ArenaRef<T> handle)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // SAFETY: SizeOf<T> and AlignOf<T> are pure layout queries for unmanaged T.
        nuint size = checked((nuint)Unsafe.SizeOf<T>());
        nuint align = AlignOf<T>();
        if (align > _baseAlignment)
        {
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' requires {align}-byte alignment, which exceeds the arena's base alignment ({_baseAlignment}).");
        }

        if (!TryReserve(size, align, out nuint offset))
        {
            handle = default;
            return false;
        }

        // SAFETY: TryReserve verified [offset, offset + size) is within [_basePtr, _basePtr + _capacity) and aligned.
        unsafe
        {
            // SAFETY: Destination pointer lies within owned native allocation with at least sizeof(T) bytes remaining.
            Unsafe.WriteUnaligned((byte*)_basePtr + offset, value);
        }

        handle = new ArenaRef<T>(_arenaId, _generation, offset);
        return true;
    }

    /// <summary>
    /// Allocates a contiguous byte slice of <paramref name="length"/> bytes aligned to <paramref name="alignment"/>.
    /// </summary>
    /// <param name="length">The number of bytes to allocate (must be non-negative).</param>
    /// <param name="alignment">The byte alignment (must be a power of two; defaults to 8).</param>
    /// <param name="zeroMemory">Whether to zero-initialize the allocated bytes (defaults to <see langword="false"/>).</param>
    /// <returns>A generational <see cref="ArenaSlice"/> handle.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the arena does not have enough remaining space.</exception>
    public ArenaSlice AllocateBytes(int length, int alignment = 8, bool zeroMemory = false)
    {
        if (!TryAllocateBytes(length, out ArenaSlice slice, alignment, zeroMemory))
        {
            throw new InvalidOperationException($"NativeArena exhausted: cannot allocate {length} bytes ({BytesRemaining} bytes remaining).");
        }

        return slice;
    }

    /// <summary>
    /// Attempts to allocate a contiguous byte slice of <paramref name="length"/> bytes without throwing on exhaustion.
    /// </summary>
    /// <param name="length">The number of bytes to allocate (must be non-negative).</param>
    /// <param name="slice">When this method returns <see langword="true"/>, the allocated slice; otherwise <see langword="default"/>.</param>
    /// <param name="alignment">The byte alignment (must be a power of two; defaults to 8).</param>
    /// <param name="zeroMemory">Whether to zero-initialize the allocated bytes (defaults to <see langword="false"/>).</param>
    /// <returns><see langword="true"/> if space was available; otherwise <see langword="false"/>.</returns>
    public bool TryAllocateBytes(int length, out ArenaSlice slice, int alignment = 8, bool zeroMemory = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        nuint align = ValidateAlignment(alignment);
        if (align > _baseAlignment)
        {
            throw new ArgumentOutOfRangeException(
                nameof(alignment),
                $"Requested alignment ({alignment}) cannot exceed the arena's base alignment ({_baseAlignment}).");
        }

        if (length == 0)
        {
            slice = new ArenaSlice(_arenaId, _generation, offset: 0, length: 0);
            return true;
        }

        nuint byteLen = checked((nuint)length);
        if (!TryReserve(byteLen, align, out nuint offset))
        {
            slice = default;
            return false;
        }

        if (zeroMemory && length > 0)
        {
            // SAFETY: TryReserve verified [offset, offset + byteLen) lies within the arena's allocated native block.
            unsafe
            {
                NativeMemory.Clear((byte*)_basePtr + offset, byteLen);
            }
        }

        slice = new ArenaSlice(_arenaId, _generation, offset, length);
        return true;
    }

    /// <summary>
    /// Resolves <paramref name="handle"/> to a mutable reference after verifying generation and bounds.
    /// </summary>
    /// <remarks>
    /// Do not retain or access the returned <see langword="ref"/> after calling <see cref="Reset"/> or
    /// <see cref="Dispose"/>.
    /// </remarks>
    /// <typeparam name="T">The unmanaged type referenced by <paramref name="handle"/>.</typeparam>
    /// <param name="handle">A handle previously allocated by this arena.</param>
    /// <returns>A mutable <see langword="ref"/> to the stored value.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the arena has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Thrown if <paramref name="handle"/> is null or stale.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="handle"/> lies outside allocated bounds.</exception>
    public ref T GetRef<T>(ArenaRef<T> handle)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateHandle(handle.ArenaId, handle.Generation);

        // SAFETY: SizeOf<T> is a pure layout query for unmanaged T.
        nuint size = checked((nuint)Unsafe.SizeOf<T>());
        if (handle.Offset > _offset || size > _offset - handle.Offset)
        {
            throw new ArgumentOutOfRangeException(nameof(handle), "ArenaRef offset lies outside the arena's allocated range.");
        }

        // SAFETY: Arena is live, generation matches, and [Offset, Offset + sizeof(T)) is within [0, _offset) <= _capacity.
        unsafe
        {
            // SAFETY: Pointer is live, aligned, and within bounds for unmanaged T.
            return ref Unsafe.AsRef<T>((byte*)_basePtr + handle.Offset);
        }
    }

    /// <summary>
    /// Resolves <paramref name="handle"/> to a read-only reference after verifying generation and bounds.
    /// </summary>
    /// <remarks>
    /// Do not retain or access the returned <see langword="ref readonly"/> after calling <see cref="Reset"/>
    /// or <see cref="Dispose"/>.
    /// </remarks>
    /// <typeparam name="T">The unmanaged type referenced by <paramref name="handle"/>.</typeparam>
    /// <param name="handle">A handle previously allocated by this arena.</param>
    /// <returns>A <see langword="ref readonly"/> reference to the stored value.</returns>
    public ref readonly T GetReadOnlyRef<T>(ArenaRef<T> handle)
        where T : unmanaged
    {
        return ref GetRef(handle);
    }

    /// <summary>
    /// Resolves <paramref name="slice"/> to a writable <see cref="Span{T}"/> after verifying generation and bounds.
    /// </summary>
    /// <remarks>
    /// Do not retain or access the returned <see cref="Span{T}"/> after calling <see cref="Reset"/> or
    /// <see cref="Dispose"/>.
    /// </remarks>
    /// <param name="slice">A slice previously allocated by this arena.</param>
    /// <returns>A writable <see cref="Span{T}"/> over the off-heap bytes.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the arena has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Thrown if <paramref name="slice"/> is null or stale.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="slice"/> lies outside allocated bounds.</exception>
    public Span<byte> GetSpan(ArenaSlice slice)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateHandle(slice.ArenaId, slice.Generation);

        if (slice.Length < 0 || slice.Offset > _offset || checked((nuint)slice.Length) > _offset - slice.Offset)
        {
            throw new ArgumentOutOfRangeException(nameof(slice), "ArenaSlice lies outside the arena's allocated range.");
        }

        // SAFETY: Arena is live, generation matches, and [Offset, Offset + Length) is within [0, _offset) <= _capacity.
        unsafe
        {
            return new Span<byte>((byte*)_basePtr + slice.Offset, slice.Length);
        }
    }

    /// <summary>
    /// Resolves <paramref name="slice"/> to a <see cref="ReadOnlySpan{T}"/> after verifying generation and bounds.
    /// </summary>
    /// <remarks>
    /// Do not retain or access the returned <see cref="ReadOnlySpan{T}"/> after calling <see cref="Reset"/>
    /// or <see cref="Dispose"/>.
    /// </remarks>
    /// <param name="slice">A slice previously allocated by this arena.</param>
    /// <returns>A <see cref="ReadOnlySpan{T}"/> over the off-heap bytes.</returns>
    public ReadOnlySpan<byte> GetReadOnlySpan(ArenaSlice slice)
    {
        return GetSpan(slice);
    }

    /// <summary>
    /// Checks in O(1) whether <paramref name="handle"/> belongs to the arena's current live generation and bounds.
    /// </summary>
    /// <typeparam name="T">The unmanaged value type.</typeparam>
    /// <param name="handle">The handle to test.</param>
    /// <returns><see langword="true"/> if dereferencing <paramref name="handle"/> is currently valid.</returns>
    public bool IsValid<T>(ArenaRef<T> handle)
        where T : unmanaged
    {
        if (_disposed || handle.ArenaId != _arenaId || handle.Generation == 0 || handle.Generation != _generation)
        {
            return false;
        }

        // SAFETY: SizeOf<T> is a pure layout query for unmanaged T.
        nuint size = checked((nuint)Unsafe.SizeOf<T>());
        return handle.Offset <= _offset && size <= _offset - handle.Offset;
    }

    /// <summary>
    /// Checks in O(1) whether <paramref name="slice"/> belongs to the arena's current live generation and bounds.
    /// </summary>
    /// <param name="slice">The slice handle to test.</param>
    /// <returns><see langword="true"/> if resolving <paramref name="slice"/> is currently valid.</returns>
    public bool IsValid(ArenaSlice slice)
    {
        if (_disposed || slice.ArenaId != _arenaId || slice.Generation == 0 || slice.Generation != _generation || slice.Length < 0)
        {
            return false;
        }

        return slice.Offset <= _offset && checked((nuint)slice.Length) <= _offset - slice.Offset;
    }

    /// <summary>
    /// Resets the bump pointer to zero in O(1) and increments <see cref="Generation"/>, invalidating
    /// every <see cref="ArenaRef{T}"/> and <see cref="ArenaSlice"/> minted before this call.
    /// </summary>
    /// <param name="clearMemory">Whether to zero the previously used bytes (defaults to <see langword="false"/>).</param>
    public void Reset(bool clearMemory = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (clearMemory && _offset > 0)
        {
            // SAFETY: _offset <= _capacity and _basePtr is a valid allocation of _capacity bytes.
            unsafe
            {
                NativeMemory.Clear((void*)_basePtr, _offset);
            }
        }

        _offset = 0;
        _generation = checked(_generation + 1);
    }

    /// <summary>Finalizer ensuring unmanaged memory is freed if <see cref="Dispose"/> was not called.</summary>
    [SuppressMessage("Faultline", "FL0006", Justification = "Safety-net unmanaged memory cleanup only when Dispose() was omitted; deterministic paths call Dispose() and GC.SuppressFinalize(this).")]
    ~NativeArena()
    {
        FreeNativeMemory();
    }

    /// <summary>
    /// Frees the underlying native memory block and increments <see cref="Generation"/>.
    /// Subsequent calls are safe no-ops.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _offset = 0;
        _generation = checked(_generation + 1);
        FreeNativeMemory();
        GC.SuppressFinalize(this);
    }

    private void FreeNativeMemory()
    {
        nint ptr = Interlocked.Exchange(ref _basePtr, 0);
        if (ptr != 0)
        {
            // SAFETY: ptr was allocated with NativeMemory.AlignedAlloc and is freed exactly once via atomic exchange.
            unsafe
            {
                NativeMemory.AlignedFree((void*)ptr);
            }
        }
    }

    private bool TryReserve(nuint size, nuint alignment, out nuint alignedOffset)
    {
        nuint mask = alignment - 1;
        if (_offset > nuint.MaxValue - mask)
        {
            alignedOffset = 0;
            return false;
        }

        alignedOffset = (_offset + mask) & ~mask;
        if (alignedOffset > _capacity || size > _capacity - alignedOffset)
        {
            alignedOffset = 0;
            return false;
        }

        _offset = alignedOffset + size;
        return true;
    }

    private void ValidateHandle(ulong handleArenaId, ulong handleGeneration)
    {
        if (handleArenaId == 0 || handleGeneration == 0)
        {
            throw new InvalidOperationException("Cannot dereference a default (null) arena handle.");
        }

        if (handleArenaId != _arenaId)
        {
            throw new InvalidOperationException(
                $"Cross-arena handle mismatch: handle belongs to arena #{handleArenaId}, not arena #{_arenaId}.");
        }

        if (handleGeneration != _generation)
        {
            throw new InvalidOperationException(
                $"Stale arena handle: handle generation {handleGeneration} does not match current arena generation {_generation}.");
        }
    }

    private static nuint ValidatePositiveInt(int value, string paramName)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, 0, paramName);
        return checked((nuint)value);
    }

    private static nuint ValidateAlignment(int alignment)
    {
        if (alignment <= 0 || !BitOperations.IsPow2(alignment))
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be a positive power of two.");
        }

        return checked((nuint)alignment);
    }

    private static nuint AlignOf<T>()
        where T : unmanaged
    {
        AlignProbe<T> probe = new(0, default);

        // SAFETY: Both refs point into the same stack-allocated AlignProbe<T> value; ByteOffset returns the exact CLR alignment offset for Sequential/Explicit structs.
        nint offset = Unsafe.ByteOffset(ref probe.Pad, ref Unsafe.As<T, byte>(ref probe.Value));
        if (offset > 0 && BitOperations.IsPow2(checked((nuint)offset)))
        {
            return checked((nuint)offset);
        }

        // For LayoutKind.Auto structs (including ValueTuple<...>), CoreCLR reorders Value before Pad so offset <= 0;
        // the size delta of an Auto-layout probe equals the exact natural alignment of T.
        // SAFETY: SizeOf is a pure layout query on unmanaged types.
        int autoDiff = Unsafe.SizeOf<AlignProbe<AutoAligned<T>>>() - Unsafe.SizeOf<AutoAligned<T>>();
        return autoDiff > 0 && BitOperations.IsPow2(autoDiff) ? checked((nuint)autoDiff) : 1;
    }

    private struct AlignProbe<T>(byte pad, T value)
        where T : unmanaged
    {
        public byte Pad = pad;
        public T Value = value;
    }

    [StructLayout(LayoutKind.Auto)]
    private struct AutoAligned<T>
        where T : unmanaged
    {
        public T Value;
    }
}
