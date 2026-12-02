using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;

namespace MessagePack;

// Async deserialization uses a two-pass approach.
// Pass 1 reads the message boundary, and pass 2 synchronously deserializes the pinned buffer.
// True async, where we check and refill the buffer at each message element,
// has too much performance impact (even if .NET 11's async runtime may improve this somewhat).
// Adding complex code that checks buffer sizes and switches back and forth with sync just to cover that performance loss is wasted effort.
// Allocating a buffer and processing it synchronously in one go is the foundation of performance,
// and serializers are well suited to this kind of processing in the first place.
// This is because a message boundary is a clear block, and a single block is never extremely large.
// Skip processing is lighter than an actual Read, so the performance concern about being two-pass mostly does not apply,
// and at least it is better than true async.
// PipeReader (consumed, examined) is well suited to this kind of processing,
// and by delegating the complex buffer management to PipeReader,
// the scanner code that reads the actual message boundaries stayed small.

public static partial class MessagePackSerializer
{
    /// <summary>
    /// Deserializes one value from <paramref name="pipeReader"/>.
    /// The value is buffered completely, up to <see cref="MessagePackSerializerOptions.MaxBufferedMessageSize"/>, then parsed. Bytes after it stay unconsumed.
    /// </summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static ValueTask<T> DeserializeAsync<T>(PipeReader pipeReader, CancellationToken cancellationToken = default)
    {
        return DeserializeAsync<T>(pipeReader, MessagePackSerializerOptions.Default, cancellationToken);
    }

    /// <inheritdoc cref="DeserializeAsync{T}(PipeReader, CancellationToken)"/>
    public static async ValueTask<T> DeserializeAsync<T>(PipeReader pipeReader, MessagePackSerializerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var maxMessageSize = options.MaxBufferedMessageSize;
        var finder = new MessageBoundaryFinder(options.MessageProcessor);
        while (true)
        {
            var result = await pipeReader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var buffer = result.Buffer;
            // every way out of this iteration hands the read back. A size, truncation or boundary-scan failure used to
            // propagate with the read still in progress, so a caller that caught the exception and read again got
            // "Reading is already in progress" instead of its data (or the next message). The failed bytes are consumed
            // when their boundary is known (the framed and fast paths), otherwise left in place and examined to the end
            var advanced = false;
            try
            {
                if (result.IsCanceled)
                {
                    // nothing was looked at: hand the bytes back unexamined, so the next read returns them at once
                    // (examined to the end, a Pipe waits for more data although a complete message may be buffered)
                    advanced = true;
                    pipeReader.AdvanceTo(buffer.Start);
                    throw new OperationCanceledException("The PipeReader read was canceled");
                }

                if (result.IsCompleted)
                {
                    if (buffer.IsEmpty)
                    {
                        advanced = true;
                        pipeReader.AdvanceTo(buffer.End);
                        MessagePackSerializationException.ThrowAsyncMessageMissing();
                    }

                    // single-pass fast path.
                    // Declined when an envelope may be present (the decode entry point owns that parse) or the buffered data exceeds the cap.
                    if (options.MessageProcessor == null && buffer.Length <= maxMessageSize)
                    {
                        T value = default!;
                        var state = new DeserializeState(options.MaxDepth, buffer.Length);
                        long bytesConsumed;
                        try
                        {
                            bytesConsumed = buffer.IsSingleSegment
                                ? DeserializeSpanCore(ref value, buffer.FirstSpan, options, ref state)
                                : DeserializeSequenceCore(ref value, in buffer, options, ref state);
                        }
                        catch
                        {
                            // the failed message is consumed when its boundary is known, as on the framed path, and left
                            // in place otherwise (a boundary scan that throws on the malformed data changes nothing: the
                            // parse error is the one to report)
                            var consumed = buffer.Start;
                            try
                            {
                                if (finder.TryFindEnd(buffer))
                                {
                                    consumed = buffer.GetPosition(finder.Consumed);
                                }
                            }
                            catch
                            {
                            }
                            advanced = true;
                            pipeReader.AdvanceTo(consumed, buffer.End);
                            throw;
                        }
                        advanced = true;
                        pipeReader.AdvanceTo(buffer.GetPosition(bytesConsumed));
                        return value;
                    }
                }

                if (finder.TryFindEnd(buffer))
                {
                    if (finder.Consumed > maxMessageSize)
                    {
                        MessagePackSerializationException.ThrowBufferedMessageSizeExceeded(finder.Consumed, maxMessageSize);
                    }

                    var message = buffer.Slice(0, finder.Consumed);
                    T value = default!;
                    try
                    {
                        // pass 2: the slice is exactly one value, so the sync entry applies as-is.
                        Deserialize(in message, ref value, options);
                    }
                    catch
                    {
                        // the boundary is known even when the parse throws: consume through it. A catch, not a finally:
                        // exception filters run in the first pass, before any inner finally, so with a finally here the
                        // outer `catch when (!advanced)` still saw false, and the read was advanced a second time
                        // (ArgumentOutOfRangeException 'position'; found by the robustness suite's pipe targets)
                        advanced = true;
                        pipeReader.AdvanceTo(message.End);
                        throw;
                    }
                    advanced = true;
                    pipeReader.AdvanceTo(message.End);
                    return value;
                }

                // reject an implausible value before buffering it (headers claiming huge payloads/counts push the lower bound over the cap immediately)
                if (finder.MinimumMessageSize > maxMessageSize)
                {
                    MessagePackSerializationException.ThrowBufferedMessageSizeExceeded(finder.MinimumMessageSize, maxMessageSize);
                }

                if (result.IsCompleted)
                {
                    MessagePackSerializationException.ThrowAsyncMessageTruncated();
                }

                advanced = true;
                pipeReader.AdvanceTo(buffer.Start, buffer.End); // consumed nothing, examined everything
            }
            catch when (!advanced)
            {
                pipeReader.AdvanceTo(buffer.Start, buffer.End);
                throw;
            }
        }
    }

    /// <summary>
    /// Deserializes concatenated top-level values until the reader completes, the MessagePack counterpart of JSON Lines.
    /// Each message is buffered completely, then parsed, so memory is bounded per message rather than per stream.
    /// </summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static IAsyncEnumerable<T> DeserializeMessagesAsync<T>(PipeReader pipeReader, CancellationToken cancellationToken = default)
    {
        return DeserializeMessagesAsync<T>(pipeReader, MessagePackSerializerOptions.Default, cancellationToken);
    }

    /// <inheritdoc cref="DeserializeMessagesAsync{T}(PipeReader, CancellationToken)"/>
    public static async IAsyncEnumerable<T> DeserializeMessagesAsync<T>(PipeReader pipeReader, MessagePackSerializerOptions options, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var maxMessageSize = options.MaxBufferedMessageSize;
        var finder = new MessageBoundaryFinder(options.MessageProcessor);
        // Every yield sits between a ReadAsync and its AdvanceTo. Leaving the iterator there (the consumer breaks
        // out of its await foreach, or a size/truncation check throws) must still hand the read back, or the
        // reader's next ReadAsync fails with "reading is already in progress": the finally advances through the
        // messages already yielded, so the rest stays for the next reader.
        // The read is handed back in two ways. A consumer that leaves the enumeration, or a cancellation, gets the rest
        // back unexamined, so the next read returns it at once. Data the stream itself refuses (refused: bytes that
        // are no message, a message over the cap, a stream that ends inside one) is examined to the end, as
        // DeserializeAsync does: handed back unexamined, a caller that caught the exception and enumerated again was
        // given the same bytes at once, forever (`01 c1` on an idle pipe: 214,000 exceptions a second).
        // On a completed reader examining is not enough, every read returns at once there: what the stream refuses is
        // consumed, through the end of the message when that is known and to the end of the data otherwise (nothing
        // can follow that would make those bytes a message), so the enumeration after the exception reads what is
        // left or ends (`01 93` and a closed pipe: 142,000 exceptions a second).
        var reading = false;
        var refused = false;
        var completed = false;
        var consumed = 0L;
        ReadOnlySequence<byte> buffer = default;
        try
        {
            while (true)
            {
                var result = await pipeReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                buffer = result.Buffer;
                reading = true;
                completed = result.IsCompleted;
                consumed = 0;
                if (result.IsCanceled)
                {
                    throw new OperationCanceledException("The PipeReader read was canceled");
                }

                // completed reader: single-pass drain, the parser finds each boundary itself
                if (result.IsCompleted && options.MessageProcessor == null && buffer.Length <= maxMessageSize)
                {
                    var position = 0L;
                    var tail = buffer;
                    while (position < buffer.Length)
                    {
                        // the token is otherwise only observed by ReadAsync: a consumer that cancels between elements
                        // must not receive the rest of an already-buffered batch
                        cancellationToken.ThrowIfCancellationRequested();
                        T value = default!;
                        var state = new DeserializeState(options.MaxDepth, tail.Length); // every message its own state
                        long length;
                        try
                        {
                            length = tail.IsSingleSegment
                                ? DeserializeSpanCore(ref value, tail.FirstSpan, options, ref state)
                                : DeserializeSequenceCore(ref value, in tail, options, ref state);
                        }
                        catch
                        {
                            // the scan path below consumes a message whose parse throws, so the enumeration that
                            // follows starts at the next one; here the message stayed, and with the reader completed
                            // every later read returned it again (`01 a161 05` read as int: the 05 came out of an open
                            // pipe and never out of a closed one)
                            reading = false;
                            pipeReader.AdvanceTo(EndOfFailedValue(in tail), buffer.End);
                            throw;
                        }
                        position += length;
                        tail = tail.Slice(length); // from the tail, not the buffer start: the segments behind us are not walked again
                        consumed = position;
                        yield return value;
                    }
                    reading = false;
                    pipeReader.AdvanceTo(buffer.End);
                    yield break;
                }

                var batchStart = 0L;
                // the part of the buffer behind the messages already yielded: each message is sliced off its start, so
                // the segments in front are not walked again (buffer.Slice(batchStart, ...) starts at the first segment
                // every time, messages x segments in a large many-segment buffer: 4 MiB of one-byte messages in 4 KB
                // segments took 2.4 seconds)
                var rest = buffer;
                while (true)
                {
                    refused = true; // the scan throws on bytes that are no MessagePack
                    if (!finder.TryFindEnd(buffer))
                    {
                        break;
                    }
                    refused = false;
                    cancellationToken.ThrowIfCancellationRequested();
                    var messageEnd = finder.Consumed;
                    if (messageEnd - batchStart > maxMessageSize)
                    {
                        refused = true;
                        if (completed)
                        {
                            // its end is known: on a completed reader the message over the cap is consumed alone
                            reading = false;
                            pipeReader.AdvanceTo(rest.GetPosition(messageEnd - batchStart), buffer.End);
                        }
                        MessagePackSerializationException.ThrowBufferedMessageSizeExceeded(messageEnd - batchStart, maxMessageSize);
                    }

                    var message = rest.Slice(0, messageEnd - batchStart);
                    T value = default!;
                    try
                    {
                        Deserialize(in message, ref value, options);
                    }
                    catch
                    {
                        // the boundary is known even when the parse throws: consume through it
                        reading = false;
                        pipeReader.AdvanceTo(message.End);
                        throw;
                    }
                    finder.StartNextValue();
                    rest = rest.Slice(message.End);
                    batchStart = messageEnd;
                    consumed = batchStart;
                    yield return value;
                }

                // from here to the next read, everything that throws is the stream refusing its data
                if (finder.MinimumMessageSize - batchStart > maxMessageSize)
                {
                    MessagePackSerializationException.ThrowBufferedMessageSizeExceeded(finder.MinimumMessageSize - batchStart, maxMessageSize);
                }

                if (result.IsCompleted)
                {
                    if (buffer.Length == batchStart)
                    {
                        reading = false;
                        pipeReader.AdvanceTo(buffer.End);
                        yield break; // clean end-of-stream at a message boundary
                    }
                    MessagePackSerializationException.ThrowAsyncMessageTruncated();
                }

                refused = false;
                reading = false;
                pipeReader.AdvanceTo(rest.Start, buffer.End);
                finder.Rebase(batchStart);
            }
        }
        finally
        {
            if (reading)
            {
                HandBackUnfinishedRead(pipeReader, in buffer, consumed, refused, completed);
            }
        }
    }

    // The read a message or element stream is left in when it throws or its consumer leaves, with `consumed` bytes
    // of it yielded. Not refused (the consumer left, or a cancellation): the rest goes back unexamined, the next read
    // returns it at once. Refused on an open reader: examined to the end, the next read waits for new data. Refused
    // on a completed reader: consumed to the end, there is no boundary to stop at and nothing more to wait for.
    static void HandBackUnfinishedRead(PipeReader pipeReader, in ReadOnlySequence<byte> buffer, long consumed, bool refused, bool completed)
    {
        if (!refused)
        {
            pipeReader.AdvanceTo(buffer.GetPosition(consumed));
        }
        else if (completed)
        {
            pipeReader.AdvanceTo(buffer.End);
        }
        else
        {
            pipeReader.AdvanceTo(buffer.GetPosition(consumed), buffer.End);
        }
    }

    // What is consumed with a value whose parse threw on the completed-reader path, which has no boundary of its own
    // (the parser finds each one as it reads): `tail` starts at the value. A value the scanner can walk is consumed
    // alone, as the scan path consumes it, and the next enumeration starts behind it. Bytes the scanner cannot walk
    // either (no MessagePack, or the data ends inside the value) are consumed to the end: the reader is completed,
    // so nothing can follow that would make them a value, and left in place every later read returned them again.
    static SequencePosition EndOfFailedValue(in ReadOnlySequence<byte> tail)
    {
        try
        {
            var scanner = new MessageBoundaryFinder(null);
            if (scanner.TryFindEnd(in tail))
            {
                return tail.GetPosition(scanner.Consumed);
            }
        }
        catch
        {
        }
        return tail.End;
    }

    /// <summary>
    /// Deserializes the elements of one top-level array one at a time, buffering a single element at most.
    /// A nil in place of the array yields nothing. Bytes after the array stay unconsumed.
    /// </summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static IAsyncEnumerable<T> DeserializeElementsAsync<T>(PipeReader pipeReader, CancellationToken cancellationToken = default)
    {
        return DeserializeElementsAsync<T>(pipeReader, MessagePackSerializerOptions.Default, cancellationToken);
    }

    /// <inheritdoc cref="DeserializeElementsAsync{T}(PipeReader, CancellationToken)"/>
    public static async IAsyncEnumerable<T> DeserializeElementsAsync<T>(PipeReader pipeReader, MessagePackSerializerOptions options, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MessageProcessor is { DefinesMessageBoundaries: true })
        {
            // the array header and its elements are MessagePack tokens on the pipe; inside a container envelope they are not visible
            throw new NotSupportedException("DeserializeElementsAsync reads the elements of a MessagePack array straight off the pipe, which a container-format MessageProcessor hides; read the whole message instead.");
        }
        var count = await ReadArrayHeaderAsync(pipeReader, cancellationToken).ConfigureAwait(false);
        if (count == 0)
        {
            yield break;
        }

        // batched like DeserializeMessagesAsync, plus: stops after count elements and leaves anything past the array unconsumed
        var maxMessageSize = options.MaxBufferedMessageSize;
        var finder = new MessageBoundaryFinder(options.MessageProcessor);
        // one state for the whole array, as Deserialize<T[]> has: the elements are read in turn through it, Reset for
        // each element's bytes, and the circular-reference identity table spans them, so the array wire of Serialize
        // reads back element by element (and an element stream reads back as one array)
        var state = new DeserializeState(options.MaxDepth, 0);
        var produced = 0L;
        // the same early-exit guard as DeserializeMessagesAsync: a broken-out enumeration leaves the read
        // advanced through the elements already yielded, unexamined; data the stream refuses is examined to the end
        // on an open reader and consumed on a completed one (see HandBackUnfinishedRead)
        var reading = false;
        var refused = false;
        var completed = false;
        var consumed = 0L;
        ReadOnlySequence<byte> buffer = default;
        try
        {
            while (true)
            {
                var result = await pipeReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                buffer = result.Buffer;
                reading = true;
                completed = result.IsCompleted;
                consumed = 0;
                if (result.IsCanceled)
                {
                    throw new OperationCanceledException("The PipeReader read was canceled");
                }

                if (result.IsCompleted && options.MessageProcessor == null && buffer.Length <= maxMessageSize)
                {
                    var position = 0L;
                    var tail = buffer;
                    while (produced < count)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (position >= buffer.Length)
                        {
                            refused = true;
                            MessagePackSerializationException.ThrowAsyncArrayTruncated(count, produced);
                        }
                        T value = default!;
                        state.Reset(options.MaxDepth, tail.Length);
                        long length;
                        try
                        {
                            length = tail.IsSingleSegment
                                ? DeserializeSpanCore(ref value, tail.FirstSpan, options, ref state)
                                : DeserializeSequenceCore(ref value, in tail, options, ref state);
                        }
                        catch
                        {
                            // as the scan path below does: the element whose parse throws is consumed with its failure
                            reading = false;
                            pipeReader.AdvanceTo(EndOfFailedValue(in tail), buffer.End);
                            throw;
                        }
                        position += length;
                        tail = tail.Slice(length); // from the tail, not the buffer start: the segments behind us are not walked again
                        produced++;
                        consumed = position;
                        yield return value;
                    }
                    reading = false;
                    pipeReader.AdvanceTo(buffer.GetPosition(position)); // trailing data stays
                    yield break;
                }

                var batchStart = 0L;
                var rest = buffer; // see DeserializeMessagesAsync: elements are sliced off the start of what is left
                while (produced < count)
                {
                    refused = true; // the scan throws on bytes that are no MessagePack
                    if (!finder.TryFindEnd(buffer))
                    {
                        break;
                    }
                    refused = false;
                    cancellationToken.ThrowIfCancellationRequested();
                    var elementEnd = finder.Consumed;
                    if (elementEnd - batchStart > maxMessageSize)
                    {
                        refused = true;
                        if (completed)
                        {
                            // its end is known: on a completed reader the element over the cap is consumed alone
                            reading = false;
                            pipeReader.AdvanceTo(rest.GetPosition(elementEnd - batchStart), buffer.End);
                        }
                        MessagePackSerializationException.ThrowBufferedMessageSizeExceeded(elementEnd - batchStart, maxMessageSize);
                    }

                    var element = rest.Slice(0, elementEnd - batchStart);
                    T value = default!;
                    try
                    {
                        DeserializeElement(in element, ref value, options, ref state);
                    }
                    catch
                    {
                        reading = false;
                        pipeReader.AdvanceTo(element.End);
                        throw;
                    }
                    finder.StartNextValue();
                    rest = rest.Slice(element.End);
                    batchStart = elementEnd;
                    produced++;
                    consumed = batchStart;
                    yield return value;
                }

                if (produced == count)
                {
                    reading = false;
                    pipeReader.AdvanceTo(rest.Start); // trailing data stays
                    yield break;
                }

                // from here to the next read, everything that throws is the stream refusing its data
                refused = true;
                if (finder.MinimumMessageSize - batchStart > maxMessageSize)
                {
                    MessagePackSerializationException.ThrowBufferedMessageSizeExceeded(finder.MinimumMessageSize - batchStart, maxMessageSize);
                }

                if (result.IsCompleted)
                {
                    if (buffer.Length == batchStart)
                    {
                        MessagePackSerializationException.ThrowAsyncArrayTruncated(count, produced);
                    }
                    MessagePackSerializationException.ThrowAsyncMessageTruncated();
                }

                refused = false;
                reading = false;
                pipeReader.AdvanceTo(rest.Start, buffer.End);
                finder.Rebase(batchStart);
            }
        }
        finally
        {
            if (reading)
            {
                HandBackUnfinishedRead(pipeReader, in buffer, consumed, refused, completed);
            }
        }
    }

    // one element of an element stream: the array's state is Reset for the element's own bytes (the decoded ones
    // when an envelope processor wraps each element) and keeps the circular-reference identity table across elements
    static void DeserializeElement<T>(in ReadOnlySequence<byte> element, ref T value, MessagePackSerializerOptions options, ref DeserializeState state)
    {
        var processor = options.MessageProcessor;
        if (processor != null && processor.TryDecode(in element, out var decoded))
        {
            try
            {
                switch (decoded)
                {
                    case DecodedMessage.SourceSlice slice:
                        CheckSourceSlice(slice, element.Length);
                        var sliced = element.Slice(slice.Offset, slice.Length);
                        state.Reset(options.MaxDepth, sliced.Length);
                        DeserializeSequenceOrSpan(ref value, in sliced, options, ref state);
                        break;
                    case DecodedMessage.Buffer buffer:
                        state.Reset(options.MaxDepth, buffer.Sequence.Length);
                        DeserializeSequenceOrSpan(ref value, buffer.Sequence, options, ref state);
                        break;
                    default:
                        throw new InvalidOperationException("The message processor returned an empty DecodedMessage.");
                }
            }
            finally
            {
                decoded.Dispose();
            }
            return;
        }

        state.Reset(options.MaxDepth, element.Length);
        DeserializeSequenceOrSpan(ref value, in element, options, ref state);
    }

    static async ValueTask<long> ReadArrayHeaderAsync(PipeReader pipeReader, CancellationToken cancellationToken)
    {
        while (true)
        {
            var result = await pipeReader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var buffer = result.Buffer;
            if (result.IsCanceled)
            {
                throw new OperationCanceledException("The PipeReader read was canceled");
            }

            long count;
            int headerSize;
            bool found;
            try
            {
                found = TryReadArrayHeader(in buffer, out count, out headerSize);
                if (!found && result.IsCompleted)
                {
                    MessagePackSerializationException.ThrowAsyncMessageTruncated();
                }
            }
            catch
            {
                // a value that is not an array, or a truncated header: the read is released with nothing consumed and
                // nothing examined, so the caller's next read returns the same data at once instead of waiting for more
                pipeReader.AdvanceTo(buffer.Start);
                throw;
            }
            if (found)
            {
                pipeReader.AdvanceTo(buffer.GetPosition(headerSize));
                return count;
            }

            pipeReader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    static bool TryReadArrayHeader(in ReadOnlySequence<byte> buffer, out long count, out int headerSize)
    {
        count = 0;
        headerSize = 0;
        if (buffer.IsEmpty)
        {
            return false;
        }

        Span<byte> header = stackalloc byte[5];
        var available = (int)Math.Min(buffer.Length, 5);
        buffer.Slice(0, available).CopyTo(header);
        var code = header[0];
        if ((code & 0xF0) == MessagePackCode.MinFixArray)
        {
            count = code & 0b0000_1111;
            headerSize = 1;
            return true;
        }
        switch (code)
        {
            case MessagePackCode.Nil: // nil in place of the array: zero elements
                headerSize = 1;
                return true;
            case MessagePackCode.Array16:
                if (available < 3)
                {
                    return false;
                }
                count = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(1));
                headerSize = 3;
                return true;
            case MessagePackCode.Array32:
                if (available < 5)
                {
                    return false;
                }
                count = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(1));
                headerSize = 5;
                return true;
            default:
                throw new MessagePackSerializationException($"DeserializeElementsAsync expects a top-level array but found code 0x{code:x2}");
        }
    }
}
