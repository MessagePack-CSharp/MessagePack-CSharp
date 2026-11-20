using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;

namespace MessagePack;

// We provide both sync Stream and async Stream overloads.
// Sync support for Stream is important.
// Sync I/O and async I/O are different things, and sync-over-async on top of async I/O is not a substitute.

public static partial class MessagePackSerializer
{
    static readonly StreamPipeWriterOptions StreamWriterOptions = new(leaveOpen: true);
    static readonly StreamPipeReaderOptions StreamReaderOptions = new(leaveOpen: true);

    /// <summary>Serializes <paramref name="value"/> and writes the MessagePack bytes to <paramref name="stream"/> synchronously.</summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static void Serialize<T>(Stream stream, T value)
    {
        Serialize(stream, value, MessagePackSerializerOptions.Default);
    }

    /// <inheritdoc cref="Serialize{T}(Stream, T)"/>
    [SkipLocalsInit]
    public static void Serialize<T>(Stream stream, T value, MessagePackSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
#if NET9_0_OR_GREATER
        if (!options.Resolver.TryGetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T>(out var formatter))
        {
            SerializeStreamCompatible(stream, value, options);
            return;
        }

        Span<byte> scratch = stackalloc byte[SerializeScratchSize];
        var buffer = new ArrayPoolListWriteBuffer(scratch);
        try
        {
            var state = new SerializeState(options.MaxDepth);
            formatter.Serialize(ref buffer, ref state, value);
            var segments = buffer.GetWrittenSegments();
            WriteMessageToStream(stream, ref segments, options.MessageProcessor);
        }
        finally
        {
            buffer.Dispose();
        }

        static void SerializeStreamCompatible(Stream stream, T value, MessagePackSerializerOptions options)
#endif
        {
            var buffer = new CompatibleArrayPoolListWriteBuffer();
            try
            {
                var state = new SerializeState(options.MaxDepth);
                options.Resolver.GetFormatter<CompatibleArrayPoolListWriteBuffer, CompatibleReadOnlySpanReadBuffer, T>().Serialize(ref buffer, ref state, value);
                var segments = buffer.GetWrittenSegments();
                WriteMessageToStream(stream, ref segments, options.MessageProcessor);
            }
            finally
            {
                buffer.Dispose();
            }
        }

        static void WriteMessageToStream(Stream stream, ref BufferSegments segments, MessagePackMessageProcessor? processor)
        {
            if (processor != null && TryEncodeToArray(segments, processor, out var encoded))
            {
                stream.Write(encoded, 0, encoded.Length);
                return;
            }

            segments.Reset(); // a declined TryEncode consumed the iterator
            while (segments.TryGetNext(out var segment))
            {
#if NETSTANDARD2_0
            var rented = ArrayPool<byte>.Shared.Rent(segment.Length);
            try
            {
                segment.CopyTo(rented);
                stream.Write(rented, 0, segment.Length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
#else
                stream.Write(segment);
#endif
            }
        }
    }

    /// <summary>
    /// Deserializes a value from <paramref name="stream"/> synchronously.
    /// The stream is read to its end, bounded by <see cref="MessagePackSerializerOptions.MaxBufferedMessageSize"/>.
    /// On a seekable stream without a MessageProcessor, the position is left just past the value, so trailing data stays readable.
    /// </summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static T Deserialize<T>(Stream stream)
    {
        return Deserialize<T>(stream, MessagePackSerializerOptions.Default);
    }

    /// <inheritdoc cref="Deserialize{T}(Stream)"/>
    public static T Deserialize<T>(Stream stream, MessagePackSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // An exposable MemoryStream deserializes straight over its buffer, with no copy, no rent and no buffering cap
        // (the data is already in memory, same as the span entry).
        if (stream is MemoryStream memoryStream && memoryStream.TryGetBuffer(out var exposed))
        {
            return DeserializeFromMemoryStream<T>(memoryStream, exposed, options);
        }

        var rented = ReadStreamToPooled(stream, options.MaxBufferedMessageSize, out var length);
        try
        {
            var source = rented.AsSpan(0, length);
            T value = default!;

            var processor = options.MessageProcessor;
            if (processor != null && processor.TryDecode(source, out var decoded))
            {
                try
                {
                    DeserializeDecoded(ref value, in decoded, source, options);
                }
                finally
                {
                    decoded.Dispose();
                }
                return value; // an envelope owns the whole message: no positional rewind
            }

            var state = new DeserializeState(options.MaxDepth, source.Length);
            var consumed = DeserializeSpanCore(ref value, source, options, ref state);
            if (stream.CanSeek && consumed < length)
            {
                stream.Seek(consumed - length, SeekOrigin.Current); // hand trailing bytes back
            }
            return value;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    static T DeserializeFromMemoryStream<T>(MemoryStream stream, ArraySegment<byte> exposed, MessagePackSerializerOptions options)
    {
        // a Position past the Length (legal for a MemoryStream) reads as an empty stream, as it does for every other one
        var position = (int)Math.Min(stream.Position, stream.Length);
        var source = exposed.AsSpan(position, (int)(stream.Length - position));
        T value = default!;

        var processor = options.MessageProcessor;
        if (processor != null && processor.TryDecode(source, out var decoded))
        {
            try
            {
                DeserializeDecoded(ref value, in decoded, source, options);
            }
            finally
            {
                decoded.Dispose();
            }
            stream.Position = stream.Length; // an envelope owns the whole message
            return value;
        }

        var state = new DeserializeState(options.MaxDepth, source.Length);
        var consumed = DeserializeSpanCore(ref value, source, options, ref state);
        stream.Position = position + consumed;
        return value;
    }

    // Reads the stream to its end into a pooled array whose OWNERSHIP passes to the caller: the caller returns it
    // (Deserialize's finally). Only the paths that throw before returning, and so never hand it over, return it here.
    static byte[] ReadStreamToPooled(Stream stream, long maxMessageSize, out int length)
    {
        maxMessageSize = Math.Min(maxMessageSize, Array.MaxLength);

        var initialSize = 4096;
        if (stream.CanSeek)
        {
            var remaining = stream.Length - stream.Position;
            if (remaining > maxMessageSize)
            {
                MessagePackSerializationException.ThrowBufferedMessageSizeExceeded(remaining, maxMessageSize);
            }
            initialSize = (int)Math.Max(remaining, 1);
        }

        // read at most one byte past the cap: a message of exactly the cap is legal, and the byte after it is what
        // proves the input is over. Reads used to fill whatever the pool handed out (a power of two), so a 100 MB cap
        // let a hostile stream push 128 MB through before the rejection
        var limit = (int)Math.Min(maxMessageSize + 1, Array.MaxLength);
        var rented = ArrayPool<byte>.Shared.Rent(Math.Min(initialSize, limit));
        length = 0;
        try
        {
            while (true)
            {
                var readable = Math.Min(rented.Length, limit);
                if (length == readable)
                {
                    if (length > maxMessageSize)
                    {
                        MessagePackSerializationException.ThrowBufferedMessageSizeExceeded(length, maxMessageSize);
                    }
                    var grown = ArrayPool<byte>.Shared.Rent((int)Math.Min((long)rented.Length * 2, limit));
                    Array.Copy(rented, grown, length);
                    ArrayPool<byte>.Shared.Return(rented);
                    rented = grown;
                    readable = Math.Min(rented.Length, limit);
                }

                var read = stream.Read(rented, length, readable - length);
                if (read == 0)
                {
                    if (length > maxMessageSize)
                    {
                        MessagePackSerializationException.ThrowBufferedMessageSizeExceeded(length, maxMessageSize);
                    }
                    return rented;
                }
                length += read;
            }
        }
        catch
        {
            // the cap checks and a faulting Read alike: the array goes back to the pool
            ArrayPool<byte>.Shared.Return(rented);
            throw;
        }
    }

    /// <summary>Serializes <paramref name="value"/> and writes the MessagePack bytes to <paramref name="stream"/> asynchronously. The stream is flushed and left open.</summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static Task SerializeAsync<T>(Stream stream, T value, CancellationToken cancellationToken = default)
    {
        return SerializeAsync(stream, value, MessagePackSerializerOptions.Default, cancellationToken);
    }

    /// <inheritdoc cref="SerializeAsync{T}(Stream, T, CancellationToken)"/>
    public static async Task SerializeAsync<T>(Stream stream, T value, MessagePackSerializerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pipeWriter = PipeWriter.Create(stream, StreamWriterOptions);
        try
        {
            await SerializeAsync(pipeWriter, value, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await pipeWriter.CompleteAsync(exception).ConfigureAwait(false); // discard, don't flush garbage
            throw;
        }
        await pipeWriter.CompleteAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Deserializes a value from <paramref name="stream"/> asynchronously and leaves it open.
    /// On a seekable stream without a MessageProcessor, the position is left just past the value, so trailing data stays readable.
    /// A non-seekable stream cannot give read-ahead back, so read consecutive values there with <see cref="DeserializeMessagesAsync{T}(Stream, CancellationToken)"/>.
    /// </summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static ValueTask<T> DeserializeAsync<T>(Stream stream, CancellationToken cancellationToken = default)
    {
        return DeserializeAsync<T>(stream, MessagePackSerializerOptions.Default, cancellationToken);
    }

    /// <inheritdoc cref="DeserializeAsync{T}(Stream, CancellationToken)"/>
    public static async ValueTask<T> DeserializeAsync<T>(Stream stream, MessagePackSerializerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        // An exposable MemoryStream skips the pipe entirely. It completes synchronously, and unlike the pipe path the
        // position lands exactly past the value, so trailing data stays readable. The pipe path observes the token in
        // ReadAsync; this one has no await, so it checks up front (as v3 did) to keep the two consistent.
        if (stream is MemoryStream memoryStream && memoryStream.TryGetBuffer(out var exposed))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return DeserializeFromMemoryStream<T>(memoryStream, exposed, options);
        }

        var pipeReader = PipeReader.Create(stream, StreamReaderOptions);
        try
        {
            T value = await DeserializeAsync<T>(pipeReader, options, cancellationToken).ConfigureAwait(false);

            // The pipe consumed exactly one value but pulled read-ahead from the stream. Whatever it still buffers is
            // that over-read, so hand it back before Complete discards it. Same contract as the sync overload, including
            // its envelope carve-out (with a MessageProcessor the envelope owns the whole message). TryRead never touches
            // the stream, it only exposes already-buffered bytes.
            HandBackReadAhead(stream, pipeReader, options);
            return value;
        }
        finally
        {
            await pipeReader.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc cref="SerializeMessagesAsync{T}(PipeWriter, IAsyncEnumerable{T}, CancellationToken)"/>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static Task SerializeMessagesAsync<T>(Stream stream, IAsyncEnumerable<T> source, CancellationToken cancellationToken = default)
    {
        return SerializeMessagesAsync(stream, source, MessagePackSerializerOptions.Default, cancellationToken);
    }

    /// <inheritdoc cref="SerializeMessagesAsync{T}(PipeWriter, IAsyncEnumerable{T}, CancellationToken)"/>
    public static async Task SerializeMessagesAsync<T>(Stream stream, IAsyncEnumerable<T> source, MessagePackSerializerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pipeWriter = PipeWriter.Create(stream, StreamWriterOptions);
        try
        {
            await SerializeMessagesAsync(pipeWriter, source, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await pipeWriter.CompleteAsync(exception).ConfigureAwait(false);
            throw;
        }
        await pipeWriter.CompleteAsync().ConfigureAwait(false);
    }

    /// <inheritdoc cref="SerializeMessagesAsync{T}(PipeWriter, IAsyncEnumerable{T}, CancellationToken)"/>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static Task SerializeMessagesAsync<T>(Stream stream, IEnumerable<T> source, CancellationToken cancellationToken = default)
    {
        return SerializeMessagesAsync(stream, source, MessagePackSerializerOptions.Default, cancellationToken);
    }

    /// <inheritdoc cref="SerializeMessagesAsync{T}(PipeWriter, IAsyncEnumerable{T}, CancellationToken)"/>
    public static async Task SerializeMessagesAsync<T>(Stream stream, IEnumerable<T> source, MessagePackSerializerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pipeWriter = PipeWriter.Create(stream, StreamWriterOptions);
        try
        {
            await SerializeMessagesAsync(pipeWriter, source, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await pipeWriter.CompleteAsync(exception).ConfigureAwait(false);
            throw;
        }
        await pipeWriter.CompleteAsync().ConfigureAwait(false);
    }

    /// <inheritdoc cref="SerializeElementsAsync{T}(PipeWriter, IAsyncEnumerable{T}, long, CancellationToken)"/>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static Task SerializeElementsAsync<T>(Stream stream, IAsyncEnumerable<T> source, long count, CancellationToken cancellationToken = default)
    {
        return SerializeElementsAsync(stream, source, count, MessagePackSerializerOptions.Default, cancellationToken);
    }

    /// <inheritdoc cref="SerializeElementsAsync{T}(PipeWriter, IAsyncEnumerable{T}, long, CancellationToken)"/>
    public static async Task SerializeElementsAsync<T>(Stream stream, IAsyncEnumerable<T> source, long count, MessagePackSerializerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pipeWriter = PipeWriter.Create(stream, StreamWriterOptions);
        try
        {
            await SerializeElementsAsync(pipeWriter, source, count, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await pipeWriter.CompleteAsync(exception).ConfigureAwait(false);
            throw;
        }
        await pipeWriter.CompleteAsync().ConfigureAwait(false);
    }

    /// <inheritdoc cref="SerializeElementsAsync{T}(PipeWriter, IAsyncEnumerable{T}, long, CancellationToken)"/>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static Task SerializeElementsAsync<T>(Stream stream, IEnumerable<T> source, long count, CancellationToken cancellationToken = default)
    {
        return SerializeElementsAsync(stream, source, count, MessagePackSerializerOptions.Default, cancellationToken);
    }

    /// <inheritdoc cref="SerializeElementsAsync{T}(PipeWriter, IAsyncEnumerable{T}, long, CancellationToken)"/>
    public static async Task SerializeElementsAsync<T>(Stream stream, IEnumerable<T> source, long count, MessagePackSerializerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pipeWriter = PipeWriter.Create(stream, StreamWriterOptions);
        try
        {
            await SerializeElementsAsync(pipeWriter, source, count, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await pipeWriter.CompleteAsync(exception).ConfigureAwait(false);
            throw;
        }
        await pipeWriter.CompleteAsync().ConfigureAwait(false);
    }

    /// <inheritdoc cref="DeserializeMessagesAsync{T}(PipeReader, CancellationToken)"/>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static IAsyncEnumerable<T> DeserializeMessagesAsync<T>(Stream stream, CancellationToken cancellationToken = default)
    {
        return DeserializeMessagesAsync<T>(stream, MessagePackSerializerOptions.Default, cancellationToken);
    }

    /// <inheritdoc cref="DeserializeMessagesAsync{T}(PipeReader, CancellationToken)"/>
    public static async IAsyncEnumerable<T> DeserializeMessagesAsync<T>(Stream stream, MessagePackSerializerOptions options, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pipeReader = PipeReader.Create(stream, StreamReaderOptions);
        var ended = false;
        try
        {
            await foreach (var value in DeserializeMessagesAsync<T>(pipeReader, options, cancellationToken).ConfigureAwait(false))
            {
                yield return value;
            }
            ended = true;
        }
        finally
        {
            // a broken-out enumeration leaves the next messages buffered in the pipe: hand them back like the
            // single-value overload before Complete discards them
            HandBackReadAhead(stream, pipeReader, options, wholeStreamIsOneMessage: false, examinedBytesToo: !ended);
            await pipeReader.CompleteAsync().ConfigureAwait(false);
        }
    }

    // The pipe consumed exactly what the caller asked for but pulled read-ahead from the stream. Whatever it still
    // buffers is that over-read, so hand it back before Complete discards it. Same contract as the sync overload,
    // including its envelope carve-out (with a MessageProcessor the envelope owns the whole message). TryRead never
    // touches the stream, it only exposes already-buffered bytes.
    static void HandBackReadAhead(Stream stream, PipeReader pipeReader, MessagePackSerializerOptions options, bool wholeStreamIsOneMessage = true, bool examinedBytesToo = false)
    {
        // the single-value overloads keep the envelope carve-out; the message and element streams consume exactly
        // at message boundaries whatever the processor (the finder walks envelopes and container frames alike), so
        // whatever the pipe still buffers is the next messages' bytes and goes back to the stream
        if (stream.CanSeek && (options.MessageProcessor == null || !wholeStreamIsOneMessage))
        {
            if (!pipeReader.TryRead(out var trailing))
            {
                // TryRead has nothing to show for bytes that were all examined, which is how a message or element
                // stream hands back data it refused (and all there is when nothing is buffered). A canceled read
                // returns what is buffered whatever was examined, and the reader is completed right after this.
                if (!examinedBytesToo)
                {
                    return;
                }
                pipeReader.CancelPendingRead();
                if (!pipeReader.TryRead(out trailing))
                {
                    return;
                }
            }
            var unread = trailing.Buffer.Length;
            pipeReader.AdvanceTo(trailing.Buffer.End);
            if (unread > 0)
            {
                stream.Seek(-unread, SeekOrigin.Current);
            }
        }
    }

    /// <inheritdoc cref="DeserializeElementsAsync{T}(PipeReader, CancellationToken)"/>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static IAsyncEnumerable<T> DeserializeElementsAsync<T>(Stream stream, CancellationToken cancellationToken = default)
    {
        return DeserializeElementsAsync<T>(stream, MessagePackSerializerOptions.Default, cancellationToken);
    }

    /// <inheritdoc cref="DeserializeElementsAsync{T}(PipeReader, CancellationToken)"/>
    public static async IAsyncEnumerable<T> DeserializeElementsAsync<T>(Stream stream, MessagePackSerializerOptions options, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pipeReader = PipeReader.Create(stream, StreamReaderOptions);
        var ended = false;
        try
        {
            await foreach (var value in DeserializeElementsAsync<T>(pipeReader, options, cancellationToken).ConfigureAwait(false))
            {
                yield return value;
            }
            ended = true;
        }
        finally
        {
            // the array's contract is that bytes after it stay unconsumed; on a seekable stream that means the
            // pipe's read-ahead (and, after a broken-out enumeration, the remaining elements) goes back to the stream
            HandBackReadAhead(stream, pipeReader, options, wholeStreamIsOneMessage: false, examinedBytesToo: !ended);
            await pipeReader.CompleteAsync().ConfigureAwait(false);
        }
    }
}
