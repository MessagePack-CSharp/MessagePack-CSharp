using System.Buffers.Binary;
using NativeCompressions;
using SerializerFoundation;

namespace MessagePack;

/// <summary>
/// The LZ4 Frame format as a <see cref="MessagePackMessageProcessor"/>: every message is one standard LZ4 frame, the
/// container the lz4 tool and every LZ4 implementation read, with no MessagePack envelope around it. A stream of
/// messages is a concatenation of frames, which those tools decode as one stream.
/// Unlike the v3 ext envelopes there is no size threshold and no passthrough: every message is a frame, and input
/// that is not one is rejected. Set through <see cref="Lz4MessagePackOptionsExtensions.WithLz4Frame(MessagePackSerializerOptions)"/>.
/// </summary>
public sealed class Lz4FrameProcessor : MessagePackMessageProcessor
{
    /// <summary>Default cap on the decompressed size of one message, the same 64MB as the v3 ext envelopes.</summary>
    public const long DefaultMaxDecompressedSize = Lz4BlockEnvelope.DefaultMaxDecompressedSize;
    const long MaxArrayLength = 0x7FFFFFC7; // Array.MaxLength, which netstandard2.0 lacks

    /// <summary>
    /// Cap on the decompressed size of one message (decompression-bomb guard, CWE-409). A frame that declares its content
    /// size is rejected from the header; one that does not is decompressed into a buffer that never grows past the cap.
    /// </summary>
    public long MaxDecompressedSize { get; }

    /// <summary>
    /// The dictionary every frame is compressed with and decompressed through (raw content: bytes typical of the
    /// messages, which the codec matches against), empty for none. See the constructor for the contract.
    /// </summary>
    public ReadOnlyMemory<byte> Dictionary { get; }

    /// <summary>The id frames written with <see cref="Dictionary"/> carry in their header (0 for none).</summary>
    public uint DictionaryId { get; }

    readonly LZ4Dictionary? dictionary;
    readonly LZ4DecompressionOptions decodeOptions;

    public Lz4FrameProcessor()
        : this(DefaultMaxDecompressedSize)
    {
    }

    /// <param name="maxDecompressedSize">Cap on the decompressed size of one message; the default is <see cref="DefaultMaxDecompressedSize"/>.</param>
    public Lz4FrameProcessor(long maxDecompressedSize)
        : this(maxDecompressedSize, ReadOnlyMemory<byte>.Empty, 0)
    {
    }

    /// <param name="maxDecompressedSize">Cap on the decompressed size of one message; the default is <see cref="DefaultMaxDecompressedSize"/>.</param>
    /// <param name="dictionary">
    /// A raw-content dictionary (up to 64 KB of bytes typical of the messages) every frame is compressed with and
    /// decompressed through; empty for none. Writer and reader must hold the same dictionary. The frames carry
    /// <paramref name="dictionaryId"/> in their header, and a frame that declares a different id is refused (a frame
    /// declaring none is read, with the dictionary as history it never references).
    /// </param>
    /// <param name="dictionaryId">The id written into the frame header for the dictionary, so a reader can tell a mismatch; 0 writes none.</param>
    public Lz4FrameProcessor(long maxDecompressedSize, ReadOnlyMemory<byte> dictionary, uint dictionaryId)
    {
        if (maxDecompressedSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDecompressedSize));
        }
        if (dictionary.IsEmpty && dictionaryId != 0)
        {
            throw new ArgumentException("A dictionary id needs a dictionary.", nameof(dictionaryId));
        }
        MaxDecompressedSize = maxDecompressedSize;
        Dictionary = dictionary;
        DictionaryId = dictionaryId;
        if (!dictionary.IsEmpty)
        {
            this.dictionary = LZ4Dictionary.Create(dictionary.Span, dictionaryId);
            decodeOptions = new LZ4DecompressionOptions { Dictionary = this.dictionary };
        }
    }

    LZ4CompressionOptions EncodeOptions(long contentSize) => dictionary is null
        ? new LZ4CompressionOptions { ContentSize = (ulong)contentSize }
        : new LZ4CompressionOptions { ContentSize = (ulong)contentSize, Dictionary = dictionary };

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    void ThrowDictionaryMismatch(uint frameDictionaryId) => throw new MessagePackSerializationException(dictionary is null
        ? $"The LZ4 frame was compressed with dictionary {frameDictionaryId}, and this reader has no dictionary; configure the processor with it (WithLz4Frame(dictionary, dictionaryId))."
        : $"The LZ4 frame was compressed with dictionary {frameDictionaryId}, and this reader holds dictionary {DictionaryId}.");

    // ---- write side ----

    // The streaming encoder compresses the message segment by segment straight into the output (no flattening copy,
    // no staging of the frame), declaring the content size in the frame header so a reader sizes its buffer from
    // the header and applies its cap before decompressing anything. Block boundaries follow the block size, not the
    // segment boundaries, so the frame is the one the one-shot compress would write. The native context is cached
    // in a single slot (see ZstandardCodec): uncontended use never allocates, a second thread creates its own.
    //
    // Windows: every encoder call writes into a window the output provides at the size asked for, so that size is what
    // an IBufferWriter allocates or rents.
    // - A message under one block never completes a block before the frame ends, so every call fits the whole frame's
    //   one-shot bound (LZ4.GetMaxCompressedLength), tens of bytes over the message. The encoder's own bound would ask
    //   ~64KB for any input, because it assumes a nearly full block is already buffered.
    // - A larger message gets one call per staging segment, in windows from the encoder's bound for that segment. These
    //   hold at least a block, which keeps every block full: a call that completes a block in a fresh window smaller
    //   than that makes the encoder flush a partial block instead, and the frame changes. A segment is not cut into
    //   smaller calls to bound the window (as LZ4Stream does at 1MB), although the staging buffer's segments double up
    //   to 1GB: lz4 can drop its history at a call boundary, and on repetitive data each extra boundary then costs a
    //   period of literals (1MB pieces made an int[4M] of i%1000*1000 compress to 99,682 B against 89,948 B a call
    //   per segment; NativeCompressions 1.2.0 and 1.3.0 alike).
    // The call that takes the last byte also ends the frame (isFinalBlock), the frame ending counted in its window.
    // Sized this way every call returns Done at once; DestinationTooSmall is still followed by another window, and
    // InvalidData or a call without progress is a codec fault (the encoder reports failure instead of throwing). The
    // segments are checked against the declared length, which a mismatch would otherwise reach only as InvalidData at
    // the frame's end.
    const int BlockSize = 64 * 1024; // EncodeOptions leaves BlockSizeId at Default, which lz4 reads as 64KB

    sealed class EncoderBox
    {
        public LZ4Encoder Encoder = new();
    }

    EncoderBox? encoderCache;

    EncoderBox RentEncoder() => Interlocked.Exchange(ref encoderCache, null) ?? new EncoderBox();

    void ReturnEncoder(EncoderBox box)
    {
        if (Interlocked.CompareExchange(ref encoderCache, box, null) != null)
        {
            box.Encoder.Dispose(); // the slot was refilled meanwhile
        }
    }

    public override bool TryEncode(ref BufferSegments message, IBufferWriter<byte> output)
    {
        var box = RentEncoder();
        try
        {
            var encoder = box.Encoder;
            var frameBound = BeginFrame(encoder, message.Length);
            var remaining = message.Length;
            var ended = false;
            while (message.TryGetNext(out var segment))
            {
                remaining -= segment.Length;
                if (remaining < 0)
                {
                    Lz4Throws.InconsistentSegments(); // the segments hold more than the declared message
                }
                // the segment that completes the declared length ends the frame; the view never yields an empty
                // segment, so it is the last one (a further segment would overshoot above)
                ended = remaining == 0;
                bool done;
                do
                {
                    var destination = output.GetSpan(Window(encoder, frameBound, segment.Length, ended));
                    output.Advance(Step(encoder, ref segment, destination, ended, out done));
                }
                while (!done);
            }
            if (!ended)
            {
                if (remaining != 0)
                {
                    Lz4Throws.InconsistentSegments(); // the segments hold less than the declared message
                }
                var empty = ReadOnlySpan<byte>.Empty; // the empty message: a frame with no content
                bool done;
                do
                {
                    var destination = output.GetSpan(Window(encoder, frameBound, 0, isFinalBlock: true));
                    output.Advance(Step(encoder, ref empty, destination, isFinalBlock: true, out done));
                }
                while (!done);
            }
            ReturnEncoder(box);
            return true;
        }
        catch
        {
            box.Encoder.Dispose(); // a context that failed is not trusted back into the cache
            throw;
        }
    }

#if NET9_0_OR_GREATER
    public override bool TryEncode<TWriteBuffer>(ref BufferSegments message, ref TWriteBuffer output)
    {
        var box = RentEncoder();
        try
        {
            var encoder = box.Encoder;
            var frameBound = BeginFrame(encoder, message.Length);
            var remaining = message.Length;
            var ended = false;
            while (message.TryGetNext(out var segment))
            {
                remaining -= segment.Length;
                if (remaining < 0)
                {
                    Lz4Throws.InconsistentSegments();
                }
                ended = remaining == 0;
                bool done;
                do
                {
                    var destination = output.GetSpan(Window(encoder, frameBound, segment.Length, ended));
                    output.Advance(Step(encoder, ref segment, destination, ended, out done));
                }
                while (!done);
            }
            if (!ended)
            {
                if (remaining != 0)
                {
                    Lz4Throws.InconsistentSegments();
                }
                var empty = ReadOnlySpan<byte>.Empty;
                bool done;
                do
                {
                    var destination = output.GetSpan(Window(encoder, frameBound, 0, isFinalBlock: true));
                    output.Advance(Step(encoder, ref empty, destination, isFinalBlock: true, out done));
                }
                while (!done);
            }
            ReturnEncoder(box);
            return true;
        }
        catch
        {
            box.Encoder.Dispose();
            throw;
        }
    }
#endif

    // Starts a frame declaring the message length. Returns the whole frame's bound for a message under one block, the
    // window every call of that message uses, and 0 for a larger one, whose windows the encoder sizes piece by piece.
    int BeginFrame(LZ4Encoder encoder, long messageLength)
    {
        var options = EncodeOptions(messageLength);
        encoder.Reset(in options);
        return messageLength < BlockSize ? LZ4.GetMaxCompressedLength((int)messageLength, in options) : 0;
    }

    static int Window(LZ4Encoder encoder, int frameBound, int pieceLength, bool isFinalBlock)
        => frameBound != 0 ? frameBound : encoder.GetMaxCompressedLength(pieceLength, includingHeader: true, includingFooter: isFinalBlock);

    // One encoder call into the window the caller holds, returning the bytes written and whether the caller is done with
    // the piece: all of it taken (and, for the final block, the frame complete). DestinationTooSmall is followed by another
    // window; InvalidData, or a call that neither takes nor writes anything, is a codec fault.
    static int Step(LZ4Encoder encoder, ref ReadOnlySpan<byte> source, Span<byte> destination, bool isFinalBlock, out bool done)
    {
        var status = encoder.Compress(source, destination, out var consumed, out var written, isFinalBlock);
        source = source.Slice(consumed);
        done = status == OperationStatus.Done;
        if (!done && (status != OperationStatus.DestinationTooSmall || (consumed == 0 && written == 0)))
        {
            Lz4Throws.EncoderFailed(status);
        }
        return written;
    }

    // ---- read side ----

    public override bool TryDecode(ReadOnlySpan<byte> source, out DecodedMessage message)
    {
        source = Lz4FrameWalker.SkipToFrame(source);
        LZ4FrameInfo info;
        try
        {
            if (!LZ4.TryGetFrameInfo(source, out info))
            {
                Lz4Throws.InvalidEnvelope(); // a frame magic without a readable header
            }
        }
        catch (LZ4Exception)
        {
            Lz4Throws.InvalidEnvelope();
            throw;
        }
        if (info.DictionaryId != 0 && info.DictionaryId != DictionaryId)
        {
            ThrowDictionaryMismatch(info.DictionaryId); // the codec would decode garbage, or fail late
        }
        // 0 is "not carried" (the lz4 tool writes it only on request) or an empty message; either way the size is
        // discovered while decompressing under the cap
        var contentSize = info.ContentSize;
        // the cap, and the array an int-sized Rent can hold: a cap configured above Array.MaxLength used to let a
        // declaration past int.MaxValue wrap negative in the cast below
        var limit = Math.Min(MaxDecompressedSize, MaxArrayLength);
        if (contentSize > (ulong)limit)
        {
            Lz4Throws.DeclaredLengthExceedsMaximum((long)contentSize, limit);
        }
        if (contentSize > (ulong)source.Length * 255)
        {
            // LZ4 expands at most 255:1, so a 19-byte header declaring the whole cap is a lie; refusing it here keeps
            // the rental below from being the attacker's allocation (the block envelope has had this check all along)
            Lz4Throws.ImplausibleDeclaredLength((int)contentSize, source.Length);
        }
        byte[] rented;
        int written;
        if (contentSize > 0)
        {
            var expected = (int)contentSize;
            rented = ArrayPool<byte>.Shared.Rent(expected);
            try
            {
                written = dictionary is null
                    ? LZ4.Decompress(source, rented.AsSpan(0, expected))
                    : LZ4.Decompress(source, rented.AsSpan(0, expected), in decodeOptions);
            }
            catch (LZ4Exception)
            {
                ArrayPool<byte>.Shared.Return(rented);
                Lz4Throws.InvalidEnvelope();
                throw;
            }
            if (written != expected)
            {
                ArrayPool<byte>.Shared.Return(rented);
                Lz4Throws.InvalidEnvelope();
            }
        }
        else
        {
            (rented, written) = DecompressUnsized(source);
        }
        message = new DecodedMessage(new ReadOnlySequence<byte>(rented, 0, written), new RentedOwner(rented));
        return true;
    }

    public override bool TryDecode(in ReadOnlySequence<byte> source, out DecodedMessage message)
    {
        if (source.IsSingleSegment)
        {
            return TryDecode(source.FirstSpan, out message);
        }
        // the decoder wants the frame contiguous
        if (source.Length > int.MaxValue)
        {
            Lz4Throws.InvalidEnvelope(); // more than one array holds: nothing this processor could decode
        }
        var length = (int)source.Length;
        var flat = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            source.CopyTo(flat);
            return TryDecode(flat.AsSpan(0, length), out message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(flat);
        }
    }

    // a frame without a content size: decompress through the streaming decoder into a buffer that grows under the cap
    (byte[] Rented, int Written) DecompressUnsized(ReadOnlySpan<byte> source)
    {
        var cap = (int)Math.Min(MaxDecompressedSize, int.MaxValue);
        var rented = ArrayPool<byte>.Shared.Rent(Math.Min(Math.Max(source.Length * 4, 1024), cap));
        var written = 0;
        var decoder = dictionary is null ? new LZ4Decoder() : new LZ4Decoder(in decodeOptions);
        Span<byte> scratch = stackalloc byte[64]; // for the epilogue probe below (once, outside the loop)
        try
        {
            while (true)
            {
                var status = decoder.Decompress(source, rented.AsSpan(written, Math.Min(rented.Length, cap) - written), out var consumed, out var produced);
                source = source.Slice(consumed);
                written += produced;
                if (status == OperationStatus.Done)
                {
                    return (rented, written);
                }
                if (status != OperationStatus.DestinationTooSmall)
                {
                    // the whole frame is present: needing more data means it is corrupt, and the decoder reports
                    // malformed input as InvalidData rather than throwing
                    Lz4Throws.InvalidEnvelope();
                }
                if (written >= cap)
                {
                    // the output reached the cap: what remains can still be the frame's end mark (empty blocks and a
                    // checksum), which produces nothing, so let the decoder consume it block by block into a scratch
                    // buffer; a single produced byte is the bomb
                    while (true)
                    {
                        var tail = decoder.Decompress(source, scratch, out var tailConsumed, out var tailProduced);
                        source = source.Slice(tailConsumed);
                        if (tailProduced > 0)
                        {
                            Lz4Throws.DeclaredLengthExceedsMaximum(written + tailProduced, MaxDecompressedSize);
                        }
                        if (tail == OperationStatus.Done)
                        {
                            return (rented, written);
                        }
                        if (tail != OperationStatus.DestinationTooSmall || tailConsumed == 0)
                        {
                            Lz4Throws.InvalidEnvelope();
                        }
                    }
                }
                var grown = ArrayPool<byte>.Shared.Rent((int)Math.Min((long)rented.Length * 2, cap));
                rented.AsSpan(0, written).CopyTo(grown);
                ArrayPool<byte>.Shared.Return(rented);
                rented = grown;
            }
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rented);
            throw;
        }
        finally
        {
            decoder.Dispose();
        }
    }

    // ---- boundaries ----

    public override bool DefinesMessageBoundaries => true;

    public override bool TryFindMessageEnd(in ReadOnlySequence<byte> buffer, out long length) => Lz4FrameWalker.TryFindEnd(in buffer, out length);

    /// <inheritdoc/>
    public override bool TryFindMessageEnd(in ReadOnlySequence<byte> buffer, ref long position, out long length) => Lz4FrameWalker.TryFindEnd(in buffer, ref position, out length);

    sealed class RentedOwner : IDisposable
    {
        byte[]? array;

        public RentedOwner(byte[] array)
        {
            this.array = array;
        }

        public void Dispose()
        {
            var taken = Interlocked.Exchange(ref array, null);
            if (taken != null)
            {
                ArrayPool<byte>.Shared.Return(taken);
            }
        }
    }
}

// Walks an LZ4 frame by its headers only (magic, frame descriptor, then one block size per block) to find where it
// ends, without touching block data. Skippable frames in front of the message are stepped over; they are user data
// the lz4 tool may also emit.
static class Lz4FrameWalker
{
    const uint FrameMagic = 0x184D2204;
    const uint LegacyMagic = 0x184C2102;
    const uint SkippableMagic = 0x184D2A50; // 0x184D2A50 .. 0x184D2A5F
    const uint SkippableMask = 0xFFFFFFF0;

    // Steps over the skippable frames in front of the message (user data the lz4 tool may emit) and returns the LZ4
    // frame itself. The decoder stops at the end of a skippable frame as at the end of a frame, so it must never see
    // one; the header walk counted them into the message, so a cut-short one here is corruption.
    public static ReadOnlySpan<byte> SkipToFrame(ReadOnlySpan<byte> source)
    {
        while (true)
        {
            if (source.Length < 4)
            {
                Lz4Throws.NotAFrame();
            }
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(source);
            if (magic == FrameMagic)
            {
                return source;
            }
            if (magic == LegacyMagic)
            {
                throw new MessagePackSerializationException("The legacy LZ4 frame format is not supported.");
            }
            if ((magic & SkippableMask) != SkippableMagic)
            {
                Lz4Throws.NotAFrame();
            }
            if (source.Length < 8 || (uint)(source.Length - 8) < BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(4)))
            {
                Lz4Throws.InvalidEnvelope();
            }
            source = source.Slice(8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(4)));
        }
    }

    public static bool TryFindEnd(in ReadOnlySequence<byte> buffer, out long length)
    {
        long position = 0;
        return TryFindEnd(in buffer, ref position, out length);
    }

    // position: where the previous call over the same message stopped (0 for a fresh walk), so that nothing is walked
    // twice: neither the block headers of a frame received in small reads, nor the skippable frames in front of it
    // (re-walking either on every read costs reads x headers; 160,000 empty skippable frames arriving 64 bytes at a
    // time took 12 seconds). Before the frame header has been read it is the offset of the next magic number. After,
    // it is the offset of the next block header with InFrame set and the header's three facts the block walk needs in
    // the bits above the offset, so the header is not read again either. OffsetOf gives the offset in both phases.
    const long InFrame = 1L << 62;
    const int FrameFlagsShift = 56;
    const long OffsetMask = (1L << FrameFlagsShift) - 1;

    /// <summary>The byte offset a walk position stands at, without the phase and flag bits.</summary>
    public static long OffsetOf(long position) => position & OffsetMask;

    public static bool TryFindEnd(in ReadOnlySequence<byte> buffer, ref long position, out long length)
    {
        var reader = new FrameHeaderReader(in buffer, OffsetOf(position));
        Span<byte> scratch = stackalloc byte[4];
        long offset;
        bool blockChecksum;
        bool contentChecksum;
        int blockSizeId;
        if ((position & InFrame) != 0)
        {
            // resume at the block header the previous call stopped in front of
            var saved = (int)((position >> FrameFlagsShift) & 0x3F);
            blockChecksum = (saved & 1) != 0;
            contentChecksum = (saved & 2) != 0;
            blockSizeId = saved >> 2;
            offset = position & OffsetMask;
        }
        else
        {
            // resume at the magic number the previous call stopped in front of
            offset = position;
            while (true)
            {
                if (offset <= OffsetMask)
                {
                    position = offset;
                }
                if (!reader.TryRead(offset, scratch))
                {
                    length = offset + 4;
                    return false;
                }
                var magic = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
                if ((magic & SkippableMask) == SkippableMagic)
                {
                    if (!reader.TryRead(offset + 4, scratch))
                    {
                        length = offset + 8;
                        return false;
                    }
                    offset += 8L + BinaryPrimitives.ReadUInt32LittleEndian(scratch); // 8L: int + uint is uint and wraps at 0xFFFFFFF8
                    continue;
                }
                if (magic == LegacyMagic)
                {
                    throw new MessagePackSerializationException("The legacy LZ4 frame format is not supported.");
                }
                if (magic != FrameMagic)
                {
                    Lz4Throws.NotAFrame();
                }
                break;
            }

            // frame descriptor: FLG, BD, optional content size (8) and dictionary id (4), header checksum (1)
            Span<byte> descriptor = stackalloc byte[2];
            if (!reader.TryRead(offset + 4, descriptor))
            {
                length = offset + 7;
                return false;
            }
            var flags = descriptor[0];
            if ((flags >> 6) != 0b01 || (flags & 0b10) != 0)
            {
                throw new MessagePackSerializationException("Unsupported LZ4 frame version.");
            }
            blockChecksum = (flags & 0x10) != 0;
            var contentSize = (flags & 0x08) != 0;
            contentChecksum = (flags & 0x04) != 0;
            var dictionaryId = (flags & 0x01) != 0;
            blockSizeId = (descriptor[1] >> 4) & 0x07;
            if (blockSizeId < 4)
            {
                throw new MessagePackSerializationException("Invalid LZ4 frame block size.");
            }
            offset += 6 + (contentSize ? 8 : 0) + (dictionaryId ? 4 : 0) + 1;
        }
        var maxBlockSize = 1L << (8 + 2 * blockSizeId); // 4: 64KB, 5: 256KB, 6: 1MB, 7: 4MB
        var inFrame = InFrame | ((long)((blockChecksum ? 1 : 0) | (contentChecksum ? 2 : 0) | (blockSizeId << 2)) << FrameFlagsShift);

        // blocks: a 4-byte size (top bit = stored uncompressed), data, optional block checksum; 0 ends the frame
        while (true)
        {
            if (offset <= OffsetMask)
            {
                position = inFrame | offset;
            }
            if (!reader.TryRead(offset, scratch))
            {
                length = offset + 4;
                return false;
            }
            var blockSize = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            offset += 4;
            if (blockSize == 0)
            {
                offset += contentChecksum ? 4 : 0;
                break;
            }
            var dataSize = blockSize & 0x7FFFFFFF;
            if (dataSize > maxBlockSize)
            {
                throw new MessagePackSerializationException("Invalid LZ4 frame block size.");
            }
            offset += dataSize + (blockChecksum ? 4 : 0);
        }
        length = offset;
        return offset <= buffer.Length;
    }
}

// Forward-only reader for the header walk. ReadOnlySequence.Slice starts from the first segment on every call, which
// would make a walk over many block headers in a many-segment pipe buffer cost blocks x segments; this keeps the
// segment it is in and only moves forward, so offsets must not decrease between calls.
ref struct FrameHeaderReader
{
    readonly ReadOnlySequence<byte> buffer;
    ReadOnlySpan<byte> segment;
    long segmentStart;
    SequencePosition next;

    // from: the offset of the first read, where a resumed walk stopped. The reader starts on the segment that holds
    // it instead of reaching it from the first one, a TryGet for every segment in front: the walk position saved the
    // headers already seen, not the way back to them, so every read of a message cost its buffered segments once
    // more (60 MB of empty skippable frames arriving 64 bytes at a time, 15,000 segments: 84 seconds). A walk stops
    // where the read before ran out of bytes, which is in the last segment unless this read began a new one, and
    // that one is reached directly. Otherwise the segments' links are followed, which is still one step for each
    // segment in front but touches nothing of it except its index.
    public FrameHeaderReader(in ReadOnlySequence<byte> buffer, long from)
    {
        this.buffer = buffer;
        segment = default;
        segmentStart = 0;
        next = buffer.Start;
        if (from <= 0 || from >= buffer.Length || buffer.IsSingleSegment
            || !System.Runtime.InteropServices.SequenceMarshal.TryGetReadOnlySequenceSegment(buffer, out var first, out var firstIndex, out var last, out var lastIndex))
        {
            return;
        }

        var origin = first.RunningIndex + firstIndex; // offset 0 in the segments' own count
        var target = origin + from;
        var current = last;
        if (target < last.RunningIndex)
        {
            current = first;
            while (current != last && current.Next is { } following && following.RunningIndex <= target)
            {
                current = following;
            }
        }
        if (current == first || (current != last && current.Next == null))
        {
            return; // in the first segment, or a chain that does not reach its end: read from the start as before
        }
        segment = current == last ? current.Memory.Span.Slice(0, lastIndex) : current.Memory.Span;
        segmentStart = current.RunningIndex - origin;
        next = current == last ? default : new SequencePosition(current.Next, 0);
    }

    // false when the sequence ends before offset + destination.Length
    public bool TryRead(long offset, scoped Span<byte> destination)
    {
        if (buffer.Length - offset < destination.Length)
        {
            return false;
        }
        while (offset >= segmentStart + segment.Length)
        {
            segmentStart += segment.Length;
            if (!buffer.TryGet(ref next, out var memory))
            {
                return false; // unreachable after the length check
            }
            segment = memory.Span;
        }
        var index = (int)(offset - segmentStart);
        var filled = Math.Min(segment.Length - index, destination.Length);
        segment.Slice(index, filled).CopyTo(destination);
        while (filled < destination.Length)
        {
            segmentStart += segment.Length;
            if (!buffer.TryGet(ref next, out var memory))
            {
                return false;
            }
            segment = memory.Span;
            var take = Math.Min(segment.Length, destination.Length - filled);
            segment.Slice(0, take).CopyTo(destination.Slice(filled));
            filled += take;
        }
        return true;
    }
}
