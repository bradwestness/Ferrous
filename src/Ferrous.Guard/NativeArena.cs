using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Ferrous.Guard;

/// <summary>
/// A fixed-capacity, off-heap generational bump allocator backed by a single
/// <see cref="NativeMemory.AlignedAlloc(nuint, nuint)"/> block that the GC never scans.
/// </summary>
/// <remarks>
/// <para>
/// Allocations bump an offset in O(1) and return generational handles (<see cref="ArenaRef{T}"/>,
/// <see cref="ArenaSlice"/>, or <see cref="ArenaSpan{T}"/>). Calling <see cref="Reset"/> frees all
/// allocations in O(1) and bumps <see cref="Generation"/>, invalidating every previously minted handle
/// so stale reads fail fast instead of accessing recycled memory.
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
    private readonly NativeBumpBlock _block;
    private ulong _generation = 1;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="NativeArena"/> with the specified byte <paramref name="capacity"/>
    /// and power-of-two <paramref name="alignment"/>.
    /// </summary>
    public NativeArena(int capacity, int alignment = DefaultAlignment)
        : this(NativeLayout.ValidatePositiveInt(capacity, nameof(capacity)), NativeLayout.ValidateAlignment(alignment))
    {
    }

    /// <summary>
    /// Initializes a new <see cref="NativeArena"/> with the specified <see cref="nuint"/> byte
    /// <paramref name="capacity"/> and power-of-two <paramref name="alignment"/>.
    /// </summary>
    public NativeArena(nuint capacity, nuint alignment = DefaultAlignment)
    {
        _block = new NativeBumpBlock(capacity, alignment);
        _arenaId = Interlocked.Increment(ref _nextArenaId);
    }

    /// <summary>Gets the process-unique identifier for this arena instance.</summary>
    public ulong ArenaId => _arenaId;

    /// <summary>Gets the total byte capacity of this arena.</summary>
    public nuint Capacity => _block.Capacity;

    /// <summary>Gets the base alignment in bytes of this arena.</summary>
    public nuint Alignment => _block.Alignment;

    /// <summary>Gets the number of bytes currently allocated from this arena.</summary>
    public nuint BytesUsed => _block.Offset;

    /// <summary>Gets the number of unallocated bytes remaining in this arena.</summary>
    public nuint BytesRemaining => _disposed ? 0 : _block.BytesRemaining;

    /// <summary>Gets the current generation counter (incremented on every <see cref="Reset"/> and <see cref="Dispose"/>).</summary>
    public ulong Generation => _generation;

    /// <summary>Gets a value indicating whether this arena has been disposed.</summary>
    public bool IsDisposed => _disposed;

    /// <summary>Allocates zero-initialized space for an unmanaged value of type <typeparamref name="T"/>.</summary>
    public ArenaRef<T> Allocate<T>()
        where T : unmanaged
    {
        if (!TryAllocate<T>(out ArenaRef<T> handle))
        {
            throw new InvalidOperationException($"NativeArena exhausted: cannot allocate {typeof(T).Name} ({BytesRemaining} bytes remaining).");
        }

        return handle;
    }

    /// <summary>Allocates space for <typeparamref name="T"/> and initializes it with <paramref name="value"/>.</summary>
    public ArenaRef<T> Allocate<T>(T value)
        where T : unmanaged
    {
        if (!TryAllocate(value, out ArenaRef<T> handle))
        {
            throw new InvalidOperationException($"NativeArena exhausted: cannot allocate {typeof(T).Name} ({BytesRemaining} bytes remaining).");
        }

        return handle;
    }

    /// <summary>Attempts to allocate zero-initialized space for <typeparamref name="T"/> without throwing on exhaustion.</summary>
    public bool TryAllocate<T>(out ArenaRef<T> handle)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // SAFETY: SizeOf<T> and AlignOf<T> are pure layout queries for unmanaged T.
        nuint size = checked((nuint)Unsafe.SizeOf<T>());
        nuint align = ValidateTypeAlignment<T>();

        if (!_block.TryReserve(size, align, out nuint offset))
        {
            handle = default;
            return false;
        }

        _block.ClearRange(offset, size);
        handle = new ArenaRef<T>(_arenaId, _generation, offset);
        return true;
    }

    /// <summary>Attempts to allocate space for <typeparamref name="T"/> initialized with <paramref name="value"/>.</summary>
    public bool TryAllocate<T>(T value, out ArenaRef<T> handle)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // SAFETY: SizeOf<T> and AlignOf<T> are pure layout queries for unmanaged T.
        nuint size = checked((nuint)Unsafe.SizeOf<T>());
        nuint align = ValidateTypeAlignment<T>();

        if (!_block.TryReserve(size, align, out nuint offset))
        {
            handle = default;
            return false;
        }

        // SAFETY: TryReserve verified [offset, offset + size) is within [_block.BasePointer, +Capacity) and aligned.
        unsafe
        {
            // SAFETY: Destination pointer lies within owned native allocation with at least sizeof(T) bytes remaining.
            Unsafe.WriteUnaligned((byte*)_block.BasePointer + offset, value);
        }

        GC.KeepAlive(_block);
        handle = new ArenaRef<T>(_arenaId, _generation, offset);
        return true;
    }

    /// <summary>Allocates a contiguous byte slice of <paramref name="length"/> bytes aligned to <paramref name="alignment"/>.</summary>
    public ArenaSlice AllocateBytes(int length, int alignment = 8, bool zeroMemory = false)
    {
        if (!TryAllocateBytes(length, out ArenaSlice slice, alignment, zeroMemory))
        {
            throw new InvalidOperationException($"NativeArena exhausted: cannot allocate {length} bytes ({BytesRemaining} bytes remaining).");
        }

        return slice;
    }

    /// <summary>Attempts to allocate a contiguous byte slice of <paramref name="length"/> bytes without throwing on exhaustion.</summary>
    public bool TryAllocateBytes(int length, out ArenaSlice slice, int alignment = 8, bool zeroMemory = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        nuint align = NativeLayout.ValidateAlignment(alignment);
        if (align > _block.Alignment)
        {
            throw new ArgumentOutOfRangeException(
                nameof(alignment),
                $"Requested alignment ({alignment}) cannot exceed the arena's base alignment ({_block.Alignment}).");
        }

        if (length == 0)
        {
            slice = new ArenaSlice(_arenaId, _generation, offset: 0, length: 0);
            return true;
        }

        nuint byteLen = checked((nuint)length);
        if (!_block.TryReserve(byteLen, align, out nuint offset))
        {
            slice = default;
            return false;
        }

        if (zeroMemory)
        {
            _block.ClearRange(offset, byteLen);
        }

        slice = new ArenaSlice(_arenaId, _generation, offset, length);
        return true;
    }

    /// <summary>Allocates a contiguous typed slice of <paramref name="length"/> elements of <typeparamref name="T"/>.</summary>
    public ArenaSpan<T> AllocateSpan<T>(int length, bool zeroMemory = false)
        where T : unmanaged
    {
        if (!TryAllocateSpan<T>(length, out ArenaSpan<T> span, zeroMemory))
        {
            throw new InvalidOperationException(
                $"NativeArena exhausted: cannot allocate {length} {typeof(T).Name} element(s) ({BytesRemaining} bytes remaining).");
        }

        return span;
    }

    /// <summary>Allocates a contiguous typed slice initialized with a copy of <paramref name="source"/>.</summary>
    public ArenaSpan<T> AllocateSpan<T>(ReadOnlySpan<T> source)
        where T : unmanaged
    {
        if (!TryAllocateSpan(source, out ArenaSpan<T> span))
        {
            throw new InvalidOperationException(
                $"NativeArena exhausted: cannot allocate {source.Length} {typeof(T).Name} element(s) ({BytesRemaining} bytes remaining).");
        }

        return span;
    }

    /// <summary>Attempts to allocate a contiguous typed slice of <paramref name="length"/> elements of <typeparamref name="T"/>.</summary>
    public bool TryAllocateSpan<T>(int length, out ArenaSpan<T> span, bool zeroMemory = false)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        nuint align = ValidateTypeAlignment<T>();
        if (length == 0)
        {
            span = new ArenaSpan<T>(_arenaId, _generation, offset: 0, length: 0);
            return true;
        }

        if (!NativeLayout.TryComputeByteLength<T>(length, out nuint byteLen) || !_block.TryReserve(byteLen, align, out nuint offset))
        {
            span = default;
            return false;
        }

        if (zeroMemory)
        {
            _block.ClearRange(offset, byteLen);
        }

        span = new ArenaSpan<T>(_arenaId, _generation, offset, length);
        return true;
    }

    /// <summary>Attempts to allocate a contiguous typed slice initialized with a copy of <paramref name="source"/>.</summary>
    public bool TryAllocateSpan<T>(ReadOnlySpan<T> source, out ArenaSpan<T> span)
        where T : unmanaged
    {
        if (!TryAllocateSpan<T>(source.Length, out span, zeroMemory: false))
        {
            return false;
        }

        if (!source.IsEmpty)
        {
            // SAFETY: Newly reserved [span.Offset, span.Offset + source.Length * sizeof(T)) is strictly disjoint from any prior arena slice.
            unsafe
            {
                source.CopyTo(new Span<T>((byte*)_block.BasePointer + span.Offset, source.Length));
            }

            GC.KeepAlive(_block);
        }

        return true;
    }

    /// <summary>Resolves <paramref name="handle"/> to a mutable reference after verifying generation and bounds.</summary>
    public ref T GetRef<T>(ArenaRef<T> handle)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateHandle(handle.ArenaId, handle.Generation);

        // SAFETY: SizeOf<T> is a pure layout query for unmanaged T.
        nuint size = checked((nuint)Unsafe.SizeOf<T>());
        if (handle.Offset > _block.Offset || size > _block.Offset - handle.Offset)
        {
            throw new ArgumentOutOfRangeException(nameof(handle), "ArenaRef offset lies outside the arena's allocated range.");
        }

        // SAFETY: Arena is live, generation matches, and [Offset, Offset + sizeof(T)) is within [0, _block.Offset) <= Capacity.
        unsafe
        {
            // SAFETY: Pointer is live, aligned, and within bounds for unmanaged T.
            return ref Unsafe.AsRef<T>((byte*)_block.BasePointer + handle.Offset);
        }
    }

    /// <summary>Resolves <paramref name="handle"/> to a read-only reference after verifying generation and bounds.</summary>
    public ref readonly T GetReadOnlyRef<T>(ArenaRef<T> handle)
        where T : unmanaged
    {
        return ref GetRef(handle);
    }

    /// <summary>Resolves <paramref name="slice"/> to a writable <see cref="Span{T}"/> after verifying generation and bounds.</summary>
    public Span<byte> GetSpan(ArenaSlice slice)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateHandle(slice.ArenaId, slice.Generation);

        if (slice.Length < 0 || slice.Offset > _block.Offset || checked((nuint)slice.Length) > _block.Offset - slice.Offset)
        {
            throw new ArgumentOutOfRangeException(nameof(slice), "ArenaSlice lies outside the arena's allocated range.");
        }

        // SAFETY: Arena is live, generation matches, and [Offset, Offset + Length) is within [0, _block.Offset) <= Capacity.
        unsafe
        {
            return new Span<byte>((byte*)_block.BasePointer + slice.Offset, slice.Length);
        }
    }

    /// <summary>Resolves <paramref name="slice"/> to a <see cref="ReadOnlySpan{T}"/> after verifying generation and bounds.</summary>
    public ReadOnlySpan<byte> GetReadOnlySpan(ArenaSlice slice)
    {
        return GetSpan(slice);
    }

    /// <summary>Resolves <paramref name="span"/> to a writable typed <see cref="Span{T}"/> after verifying generation and bounds.</summary>
    public Span<T> GetSpan<T>(ArenaSpan<T> span)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateHandle(span.ArenaId, span.Generation);

        if (!NativeLayout.TryComputeByteLength<T>(span.Length, out nuint byteLen)
            || span.Offset > _block.Offset
            || byteLen > _block.Offset - span.Offset)
        {
            throw new ArgumentOutOfRangeException(nameof(span), "ArenaSpan lies outside the arena's allocated range.");
        }

        if (span.Length == 0)
        {
            return Span<T>.Empty;
        }

        // SAFETY: Arena is live, generation matches, and [Offset, Offset + byteLen) is aligned and within [0, _block.Offset) <= Capacity.
        unsafe
        {
            return new Span<T>((byte*)_block.BasePointer + span.Offset, span.Length);
        }
    }

    /// <summary>Resolves <paramref name="span"/> to a typed <see cref="ReadOnlySpan{T}"/> after verifying generation and bounds.</summary>
    public ReadOnlySpan<T> GetReadOnlySpan<T>(ArenaSpan<T> span)
        where T : unmanaged
    {
        return GetSpan(span);
    }

    /// <summary>Checks in O(1) whether <paramref name="handle"/> belongs to the arena's current live generation and bounds.</summary>
    public bool IsValid<T>(ArenaRef<T> handle)
        where T : unmanaged
    {
        if (_disposed || handle.ArenaId != _arenaId || handle.Generation == 0 || handle.Generation != _generation)
        {
            return false;
        }

        // SAFETY: SizeOf<T> is a pure layout query for unmanaged T.
        nuint size = checked((nuint)Unsafe.SizeOf<T>());
        return handle.Offset <= _block.Offset && size <= _block.Offset - handle.Offset;
    }

    /// <summary>Checks in O(1) whether <paramref name="slice"/> belongs to the arena's current live generation and bounds.</summary>
    public bool IsValid(ArenaSlice slice)
    {
        if (_disposed || slice.ArenaId != _arenaId || slice.Generation == 0 || slice.Generation != _generation || slice.Length < 0)
        {
            return false;
        }

        return slice.Offset <= _block.Offset && checked((nuint)slice.Length) <= _block.Offset - slice.Offset;
    }

    /// <summary>Checks in O(1) whether <paramref name="span"/> belongs to the arena's current live generation and bounds.</summary>
    public bool IsValid<T>(ArenaSpan<T> span)
        where T : unmanaged
    {
        if (_disposed || span.ArenaId != _arenaId || span.Generation == 0 || span.Generation != _generation)
        {
            return false;
        }

        return NativeLayout.TryComputeByteLength<T>(span.Length, out nuint byteLen)
            && span.Offset <= _block.Offset
            && byteLen <= _block.Offset - span.Offset;
    }

    /// <summary>
    /// Resets the bump pointer to zero in O(1) and increments <see cref="Generation"/>, invalidating
    /// every <see cref="ArenaRef{T}"/>, <see cref="ArenaSlice"/>, and <see cref="ArenaSpan{T}"/> minted before this call.
    /// </summary>
    public void Reset(bool clearMemory = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _block.Reset(clearMemory);
        _generation = checked(_generation + 1);
    }

    /// <summary>Frees the underlying native memory block and increments <see cref="Generation"/>.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _generation = checked(_generation + 1);
        _block.Dispose();
    }

    private nuint ValidateTypeAlignment<T>()
        where T : unmanaged
    {
        nuint align = NativeLayout.AlignOf<T>();
        if (align > _block.Alignment)
        {
            throw new InvalidOperationException(
                $"Type '{typeof(T).Name}' requires {align}-byte alignment, which exceeds the arena's base alignment ({_block.Alignment}).");
        }

        return align;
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
}
