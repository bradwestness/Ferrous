using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Ferrous.Concurrency;

/// <summary>
/// Factory for Rust-style split-capability typed channels (<see cref="ChannelSender{T}"/> and
/// <see cref="ChannelReceiver{T}"/>) backed by <see cref="Channel{T}"/>.
/// </summary>
public static class TypedChannel
{
    /// <summary>Creates a bounded channel with distinct sender and receiver capability handles.</summary>
    public static (ChannelSender<T> Sender, ChannelReceiver<T> Receiver) CreateBounded<T>(int capacity)
    {
        Channel<T> channel = Channel.CreateBounded<T>(capacity);
        return (new ChannelSender<T>(channel.Writer), new ChannelReceiver<T>(channel.Reader));
    }

    /// <summary>Creates an unbounded channel with distinct sender and receiver capability handles.</summary>
    public static (ChannelSender<T> Sender, ChannelReceiver<T> Receiver) CreateUnbounded<T>()
    {
        Channel<T> channel = Channel.CreateUnbounded<T>();
        return (new ChannelSender<T>(channel.Writer), new ChannelReceiver<T>(channel.Reader));
    }
}

/// <summary>
/// Send-only handle for a <see cref="TypedChannel"/>. Calling <see cref="Complete"/> consumes
/// the sender handle (<c>[ConsumesSelf]</c>) so <c>Ferrous.Ownership</c> prevents sending after close.
/// </summary>
/// <typeparam name="T">The message payload type.</typeparam>
public sealed class ChannelSender<T>
{
    private readonly ChannelWriter<T> _writer;

    internal ChannelSender(ChannelWriter<T> writer)
    {
        _writer = writer;
    }

    /// <summary>Attempts to write <paramref name="item"/> synchronously without blocking.</summary>
    public bool TrySend(T item) => _writer.TryWrite(item);

    /// <summary>Asynchronously writes <paramref name="item"/> to the channel.</summary>
    public ValueTask SendAsync(T item, CancellationToken cancellationToken = default)
    {
        return _writer.WriteAsync(item, cancellationToken);
    }

    /// <summary>Marks the channel as complete and consumes this sender handle.</summary>
    [ConsumesSelf]
    public void Complete(Exception? error = null) => _writer.Complete(error);

    /// <summary>Attempts to mark the channel as complete without throwing if already completed.</summary>
    /// <param name="error">Optional terminal exception.</param>
    /// <returns><see langword="true"/> if this call completed the channel; otherwise <see langword="false"/>.</returns>
    public bool TryComplete(Exception? error = null) => _writer.TryComplete(error);
}

/// <summary>
/// Receive-only handle for a <see cref="TypedChannel"/>.
/// </summary>
/// <typeparam name="T">The message payload type.</typeparam>
public sealed class ChannelReceiver<T>
{
    private readonly ChannelReader<T> _reader;

    internal ChannelReceiver(ChannelReader<T> reader)
    {
        _reader = reader;
    }

    /// <summary>Attempts to read an item synchronously without blocking.</summary>
    public bool TryReceive([MaybeNullWhen(false)] out T item) => _reader.TryRead(out item);

    /// <summary>Asynchronously reads the next item from the channel.</summary>
    public ValueTask<T> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        return _reader.ReadAsync(cancellationToken);
    }

    /// <summary>Streams all remaining items until the sender completes the channel.</summary>
    public async IAsyncEnumerable<T> ReceiveAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (await _reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_reader.TryRead(out T? item))
                {
                    break;
                }

                yield return item;
            }
        }
    }
}
