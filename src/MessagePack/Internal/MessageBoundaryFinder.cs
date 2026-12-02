namespace MessagePack;

// The async entries' pass 1 behind one surface: the MessagePack token scanner for plain messages and envelopes that are
// MessagePack values, or the processor's own boundary walk for containers that are not (raw LZ4 / Zstandard frames).
// Offsets are buffer-relative, like the scanner's. The processor's walk (how far it is done with the message, and its
// own state) is kept here between reads of the same message and is message-relative, so a Rebase does not touch it.
// The processor is handed the message from where it is done on, so it neither reads nor walks past what it has
// finished with: a read costs the bytes that arrived, not the message so far.
struct MessageBoundaryFinder
{
    MessagePackBoundaryScanner scanner;
    readonly MessagePackMessageProcessor? processor;
    long start;
    long consumed;
    long minimum;
    long walked;
    long state;
    // where `start` is in the buffer the last TryFindEnd saw, so the next message of the same buffer is sliced from
    // there instead of from the buffer's first segment (messages x segments otherwise); dropped by Rebase, after
    // which the buffer is a new one and start is at or near its beginning
    SequencePosition startPosition;
    SequencePosition nextStartPosition;
    bool hasStartPosition;
    // where the message offset walkedAt is in that buffer, so the next read is sliced from there and not from the
    // message's first segment: reaching the walk's offset from the start cost a step for every segment buffered so far
    // on every read (a message that arrives in 15,000 pipe segments: 60 MB at 4095 bytes a read took 1.3 seconds,
    // 480 MB under a raised cap 151 seconds). Kept while the buffer only grows; a Rebase that consumed something
    // drops it, and the next read derives it once.
    SequencePosition walkedPosition;
    long walkedAt;
    bool hasWalkedPosition;

    public MessageBoundaryFinder(MessagePackMessageProcessor? processor)
    {
        scanner = new MessagePackBoundaryScanner();
        this.processor = processor is { DefinesMessageBoundaries: true } ? processor : null;
    }

    /// <summary>Buffer offset just past the message found by the last successful <see cref="TryFindEnd"/>.</summary>
    public long Consumed => processor == null ? scanner.Consumed : consumed;

    /// <summary>The smallest buffer offset the current message can end at, for the size cap before more bytes are waited for.</summary>
    public long MinimumMessageSize => processor == null ? scanner.MinimumMessageSize : minimum;

    public bool TryFindEnd(in ReadOnlySequence<byte> buffer)
    {
        if (processor == null)
        {
            return scanner.TryFindEnd(in buffer);
        }
        var message = hasStartPosition ? buffer.Slice(startPosition) : buffer.Slice(start);
        var unwalked = message;
        if (walked >= message.Length && walked != 0)
        {
            // the walk is at or ahead of the last byte (inside a block whose data has not all arrived): nothing to look at yet
            unwalked = message.Slice(message.End);
        }
        else if (walked != 0)
        {
            if (!hasWalkedPosition)
            {
                walkedPosition = message.GetPosition(walked); // after a Rebase that consumed: once, from the message's start
            }
            else if (walked != walkedAt)
            {
                walkedPosition = message.GetPosition(walked - walkedAt, walkedPosition); // the bytes have caught up with a walk that was ahead of them
            }
            walkedAt = walked;
            hasWalkedPosition = true;
            unwalked = message.Slice(walkedPosition);
        }
        var from = walked;
        if (processor.TryFindMessageEnd(in unwalked, ref walked, ref state, out var length))
        {
            if (length < 0 || length > message.Length)
            {
                throw new InvalidOperationException($"The message processor reported a message of {length} bytes inside a {message.Length}-byte buffer.");
            }
            consumed = start + length;
            minimum = consumed;
            nextStartPosition = message.GetPosition(length);
            return true;
        }
        if (walked < from)
        {
            throw new InvalidOperationException($"The message processor moved its walk back from {from} to {walked}.");
        }
        if (walked > from && walked <= message.Length)
        {
            // where the walk stands now, taken from where this read's buffer began: what is passed is what the processor
            // has just walked, so the next read starts there without a way back to it
            walkedPosition = unwalked.GetPosition(walked - from);
            walkedAt = walked;
            hasWalkedPosition = true;
        }
        // a lower bound below the bytes already examined carries no information; saturated, since a processor may
        // report a length it read off the wire (start + long.MaxValue would wrap negative and pass every size cap)
        var bound = Math.Max(length, message.Length);
        minimum = bound > long.MaxValue - start ? long.MaxValue : start + bound;
        return false;
    }

    public void StartNextValue()
    {
        if (processor == null)
        {
            scanner.StartNextValue();
        }
        else
        {
            start = consumed;
            walked = 0;
            state = 0;
            hasWalkedPosition = false;
            startPosition = nextStartPosition;
            hasStartPosition = true;
        }
    }

    public void Rebase(long consumedBytes)
    {
        if (processor == null)
        {
            scanner.Rebase(consumedBytes);
        }
        else
        {
            start -= consumedBytes;
            consumed -= consumedBytes;
            minimum -= consumedBytes;
            hasStartPosition = false;
            if (consumedBytes != 0)
            {
                // a position into the previous sequence: the next read derives it once. Nothing consumed: the next
                // read returns the same sequence, only grown, and the position stays (dropped, every read of a
                // message that is still arriving would walk to it from the message's first segment again)
                hasWalkedPosition = false;
            }
        }
    }
}
