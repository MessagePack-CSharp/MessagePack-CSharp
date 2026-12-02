extern alias V3;
using System.Buffers;
using System.IO.Pipelines;
using MessagePack;
using Oracle = V3::MessagePack.MessagePackSerializer;


namespace MessagePack.Tests;

// Async deserialization is 2-pass: MessagePackBoundaryScanner finds where one top-level
// value ends over the PipeReader's buffered bytes (resumable at any byte position), then
// the sync core parses exactly that range. The scanner tests drive the resume machinery
// deterministically (byte-by-byte prefixes, adversarial chunking); the pipe tests cover
// the end-to-end APIs.
public class AsyncDeserializeTests
{
    static MessagePackSerializerOptions Options => MessagePackSerializerOptions.Default;

    #region boundary scanner

    static readonly object?[][] ScannerCases =
    [
        [42], [-5], [128], [-33], [70000], [-70000], [3.5], [1.5f], [true], [null],
        ["short"], [new string('あ', 100)], [new string('x', 300)], [new byte[] { 1, 2, 3 }], [new byte[300]], [new byte[70000]],
        [new object?[] { 1, "two", new object?[] { 3, 4 }, null }],
        [new Dictionary<object, object> { ["a"] = 1, ["b"] = new object?[] { 1, 2 } }],
        [DateTime.UtcNow], // ext (timestamp)
        [new object?[0]], [new Dictionary<object, object>()],
        [Enumerable.Range(0, 20).Cast<object>().ToArray()],     // array16
        [Enumerable.Range(0, 70000).Cast<object>().ToArray()],  // array32
    ];

    public static IEnumerable<object?[]> ScannerData() => ScannerCases;

    static byte[] OraclePayload(object? value)
        => Oracle.Serialize(value, V3::MessagePack.Resolvers.ContractlessStandardResolver.Options);

    [Theory]
    [MemberData(nameof(ScannerData))]
    public void Scanner_FindsExactBoundary(object? value)
    {
        var bytes = OraclePayload(value);

        // whole buffer, single segment
        {
            var scanner = new MessagePackBoundaryScanner();
            Assert.True(scanner.TryFindEnd(new ReadOnlySequence<byte>(bytes)));
            Assert.Equal(bytes.Length, scanner.Consumed);
        }

        // adversarially chunked segments
        foreach (var chunkSize in (int[])[1, 3, 16])
        {
            var scanner = new MessagePackBoundaryScanner();
            Assert.True(scanner.TryFindEnd(Chunk(bytes, chunkSize)));
            Assert.Equal(bytes.Length, scanner.Consumed);
        }

        // growing prefixes: exercises suspend/resume at every byte position, exactly the
        // PipeReader examined-but-not-consumed pattern
        {
            var scanner = new MessagePackBoundaryScanner();
            for (var i = 0; i < bytes.Length; i++)
            {
                Assert.False(scanner.TryFindEnd(new ReadOnlySequence<byte>(bytes.AsMemory(0, i))));
            }
            Assert.True(scanner.TryFindEnd(new ReadOnlySequence<byte>(bytes)));
            Assert.Equal(bytes.Length, scanner.Consumed);
        }
    }

    // token classes the oracle payloads don't produce (wide ext/map headers, every
    // fixext width), built as raw bytes; exercises TryReadToken's full cascade
    static readonly byte[][] RawTokenCases =
    [
        [0xd4, 0x01, 0xaa],                                              // fixext1
        [0xd5, 0x01, 0xaa, 0xbb],                                        // fixext2
        [0xd6, 0x01, 1, 2, 3, 4],                                        // fixext4
        [0xd7, 0x01, 1, 2, 3, 4, 5, 6, 7, 8],                            // fixext8
        [0xd8, 0x01, .. new byte[16]],                                   // fixext16
        [0xc7, 0x03, 0x01, 1, 2, 3],                                     // ext8
        [0xc8, 0x00, 0x03, 0x01, 1, 2, 3],                               // ext16
        [0xc9, 0x00, 0x00, 0x00, 0x03, 0x01, 1, 2, 3],                   // ext32
        [0xd9, 0x03, (byte)'a', (byte)'b', (byte)'c'],                   // str8
        [0xc5, 0x00, 0x03, 1, 2, 3],                                     // bin16
        [0xde, 0x00, 0x01, 0xa1, (byte)'a', 0x01],                       // map16 { "a": 1 }
        [0xdf, 0x00, 0x00, 0x00, 0x01, 0xa1, (byte)'a', 0x01],           // map32 { "a": 1 }
        [0xdd, 0x00, 0x00, 0x00, 0x01, 0xc0],                            // array32 [nil]
        [0xcd, 0x12, 0x34],                                              // uint16
        [0xcb, 1, 2, 3, 4, 5, 6, 7, 8],                                  // float64
        [0xdc, 0x27, 0x10, .. Enumerable.Repeat((byte)1, 10_000)],       // array16 of 10k fixints: the vector bulk-skip lane, incl. its resume/straddle behavior
    ];

    public static IEnumerable<object[]> RawTokenData() => RawTokenCases.Select(c => new object[] { c });

    [Theory]
    [MemberData(nameof(RawTokenData))]
    public void Scanner_RawTokens_FindExactBoundary(byte[] bytes)
    {
        // full + byte-by-byte resume + 1-byte segments (headers straddle everywhere)
        {
            var scanner = new MessagePackBoundaryScanner();
            Assert.True(scanner.TryFindEnd(new ReadOnlySequence<byte>(bytes)));
            Assert.Equal(bytes.Length, scanner.Consumed);
        }
        {
            var scanner = new MessagePackBoundaryScanner();
            for (var i = 0; i < bytes.Length; i++)
            {
                Assert.False(scanner.TryFindEnd(new ReadOnlySequence<byte>(bytes.AsMemory(0, i))));
            }
            Assert.True(scanner.TryFindEnd(new ReadOnlySequence<byte>(bytes)));
            Assert.Equal(bytes.Length, scanner.Consumed);
        }
        {
            var scanner = new MessagePackBoundaryScanner();
            Assert.True(scanner.TryFindEnd(Chunk(bytes, 1)));
            Assert.Equal(bytes.Length, scanner.Consumed);
        }
    }

    [Fact]
    public void Scanner_StopsAtFirstValueOfMany()
    {
        var first = OraclePayload(new object?[] { 1, "two", 3.5 });
        var second = OraclePayload("second");
        var scanner = new MessagePackBoundaryScanner();
        Assert.True(scanner.TryFindEnd(new ReadOnlySequence<byte>([.. first, .. second])));
        Assert.Equal(first.Length, scanner.Consumed);
    }

    [Fact]
    public void Scanner_BulkFixintSkip_DoesNotOvershootIntoNextValue()
    {
        // array16(100) of fixints followed by more fixints: the 32-wide bulk skip runs
        // 3 chunks (remaining 100 -> 4), the tail must fall back to scalar and stop at
        // exactly the boundary even though the bytes beyond it would pass the vector test
        byte[] first = [0xdc, 0x00, 0x64, .. Enumerable.Repeat((byte)1, 100)];
        byte[] second = [.. Enumerable.Repeat((byte)1, 64)];
        var scanner = new MessagePackBoundaryScanner();
        Assert.True(scanner.TryFindEnd(new ReadOnlySequence<byte>([.. first, .. second])));
        Assert.Equal(first.Length, scanner.Consumed);
    }

    [Fact]
    public void Scanner_DeeplyNested_NoStackGrowth()
    {
        // 100_000 nested single-element arrays: recursion would overflow, counting must not
        var bytes = new byte[100_001];
        bytes.AsSpan(0, 100_000).Fill(0x91);
        bytes[100_000] = MessagePackCode.Nil;
        var scanner = new MessagePackBoundaryScanner();
        Assert.True(scanner.TryFindEnd(new ReadOnlySequence<byte>(bytes)));
        Assert.Equal(bytes.Length, scanner.Consumed);
    }

    [Fact]
    public void Scanner_NeverUsedCode_Throws()
    {
        var scanner = new MessagePackBoundaryScanner();
        Assert.Throws<MessagePackSerializationException>(() =>
        {
            var s = scanner;
            s.TryFindEnd(new ReadOnlySequence<byte>(new byte[] { 0xc1 }));
        });
    }

    #endregion

    #region DeserializeAsync

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    [InlineData(7)]
    public async Task DeserializeAsync_Roundtrips(int chunkSize)
    {
        var value = new Dictionary<string, List<int>>
        {
            ["a"] = [.. Enumerable.Range(0, 100)],
            [new string('あ', 200)] = [1],
        };
        var bytes = MessagePackSerializer.Serialize(value, Options);
        var result = await MessagePackSerializer.DeserializeAsync<Dictionary<string, List<int>>>(Feed(bytes, chunkSize), Options);
        Assert.Equal(value, result);
    }

    [Fact]
    public async Task DeserializeAsync_LargeMessage_MultiSegmentPass2()
    {
        // > one pipe segment, so pass 2 takes the sequence core path
        var value = Enumerable.Range(0, 100_000).ToArray();
        var bytes = MessagePackSerializer.Serialize(value, Options);
        var result = await MessagePackSerializer.DeserializeAsync<int[]>(Feed(bytes, 4096), Options);
        Assert.Equal(value, result);
    }

    [Fact]
    public async Task DeserializeAsync_LeavesTrailingDataUnconsumed()
    {
        byte[] bytes = [.. MessagePackSerializer.Serialize(123, Options), .. MessagePackSerializer.Serialize("tail", Options)];
        var reader = Feed(bytes, 2);
        Assert.Equal(123, await MessagePackSerializer.DeserializeAsync<int>(reader, Options));
        Assert.Equal("tail", await MessagePackSerializer.DeserializeAsync<string>(reader, Options));
    }

    // a parse failure on the completed-reader fast path must still release the read: the next ReadAsync on the
    // same reader works (and the failed message was consumed, as on the framed path)
    [Fact]
    public async Task DeserializeAsync_CompletedReader_ParseFailure_ReleasesTheRead()
    {
        byte[] bytes = [.. MessagePackSerializer.Serialize("text", Options), .. MessagePackSerializer.Serialize(5, Options)];
        var reader = Feed(bytes);
        await Task.Delay(50); // let the feed complete so the fast path is taken
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () => await MessagePackSerializer.DeserializeAsync<int>(reader, Options));
        Assert.Equal(5, await MessagePackSerializer.DeserializeAsync<int>(reader, Options));
    }

    // the element stream's header read on a value that is not an array: the failure releases the read, so the
    // caller's reader stays usable
    [Fact]
    public async Task DeserializeElementsAsync_NonArray_ReleasesTheRead()
    {
        byte[] bytes = [.. MessagePackSerializer.Serialize("text", Options), .. MessagePackSerializer.Serialize(5, Options)];
        var reader = Feed(bytes);
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () =>
        {
            await foreach (var _ in MessagePackSerializer.DeserializeElementsAsync<int>(reader, Options))
            {
            }
        });
        Assert.Equal("text", await MessagePackSerializer.DeserializeAsync<string>(reader, Options)); // nothing was consumed
        Assert.Equal(5, await MessagePackSerializer.DeserializeAsync<int>(reader, Options));

        // with the writer still open: nothing was examined either, so the next read returns the same data at once
        var open = Feed(MessagePackSerializer.Serialize("text", Options), complete: false);
        await Task.Delay(50);
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () =>
        {
            await foreach (var _ in MessagePackSerializer.DeserializeElementsAsync<int>(open, Options))
            {
            }
        });
        Assert.Equal("text", await MessagePackSerializer.DeserializeAsync<string>(open, Options).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // the elements of one array share the circular-reference identity tables (as under Serialize(array) /
    // Deserialize<T[]>): the two wires are interchangeable, and an instance shared between elements stays one instance
    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(3)]
    public async Task ElementStreams_ShareCircularReferenceIdentityAcrossElements(int chunkSize)
    {
        var sharedNode = new CircularNode { Value = 1 };
        var array = new[] { new CircularNode { Value = 0, Next = sharedNode }, new CircularNode { Value = 2, Next = sharedNode }, sharedNode };
        var whole = MessagePackSerializer.Serialize(array, Options);

        // the element stream writes exactly the array wire (the second and third occurrences are back-references)
        var pipe = new Pipe();
        await MessagePackSerializer.SerializeElementsAsync(pipe.Writer, array, array.Length, Options);
        await pipe.Writer.CompleteAsync();
        var streamed = await pipe.Reader.ReadAsync();
        Assert.Equal(whole, streamed.Buffer.ToArray());
        pipe.Reader.AdvanceTo(streamed.Buffer.End);

        // and the array wire reads back element by element, with one shared instance
        var elements = new List<CircularNode>();
        await foreach (var element in MessagePackSerializer.DeserializeElementsAsync<CircularNode>(Feed(whole, chunkSize), Options))
        {
            elements.Add(element);
        }
        Assert.Equal(3, elements.Count);
        Assert.Same(elements[0].Next, elements[1].Next);
        Assert.Same(elements[0].Next, elements[2]);
        Assert.Equal(1, elements[2].Value);

        // the whole-array entry reads the element stream too (same bytes, so trivially), and a cycle inside one element still works
        var cyclic = new CircularNode { Value = 7 };
        cyclic.Next = cyclic;
        var cyclicBytes = MessagePackSerializer.Serialize(new[] { cyclic, cyclic }, Options);
        var back = new List<CircularNode>();
        await foreach (var element in MessagePackSerializer.DeserializeElementsAsync<CircularNode>(Feed(cyclicBytes, chunkSize), Options))
        {
            back.Add(element);
        }
        Assert.Same(back[0], back[0].Next);
        Assert.Same(back[0], back[1]);
    }

    [Fact]
    public async Task DeserializeAsync_EmptyStream_Throws()
    {
        await Assert.ThrowsAsync<MessagePackSerializationException>(
            async () => await MessagePackSerializer.DeserializeAsync<int>(Feed([]), Options));
    }

    [Fact]
    public async Task DeserializeAsync_TruncatedMidValue_Throws()
    {
        var bytes = MessagePackSerializer.Serialize(new string('x', 1000), Options);
        await Assert.ThrowsAsync<MessagePackSerializationException>(
            async () => await MessagePackSerializer.DeserializeAsync<string>(Feed(bytes.AsSpan(0, bytes.Length - 1).ToArray()), Options));
    }

    [Fact]
    public async Task DeserializeAsync_MessageOverCap_Throws()
    {
        var options = Options with { MaxBufferedMessageSize = 16 };
        var bytes = MessagePackSerializer.Serialize(new string('x', 1000), options);
        await Assert.ThrowsAsync<MessagePackSerializationException>(
            async () => await MessagePackSerializer.DeserializeAsync<string>(Feed(bytes), options));
    }

    [Fact]
    public async Task DeserializeAsync_ImplausibleHeader_ThrowsBeforeBuffering()
    {
        // bin32 claiming a 100MB payload: the size-cap rejection must fire from the
        // header's lower bound alone — the pipe is never completed, so anything else hangs
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(new byte[] { 0xc6, 0x06, 0x40, 0x00, 0x00 });
        var options = Options with { MaxBufferedMessageSize = 1024 };
        await Assert.ThrowsAsync<MessagePackSerializationException>(
            () => MessagePackSerializer.DeserializeAsync<byte[]>(pipe.Reader, options).AsTask().WaitAsync(TimeSpan.FromSeconds(30)));
    }

    #endregion

    #region DeserializeMessagesAsync

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    [InlineData(7)]
    public async Task DeserializeMessagesAsync_StreamsConcatenatedMessages(int chunkSize)
    {
        var messages = new[] { "first", new string('あ', 300), "", "last" };
        var bytes = messages.SelectMany(m => MessagePackSerializer.Serialize(m, Options)).ToArray();

        var seen = new List<string>();
        await foreach (var message in MessagePackSerializer.DeserializeMessagesAsync<string>(Feed(bytes, chunkSize), Options))
        {
            seen.Add(message);
        }
        Assert.Equal(messages, seen);
    }

    [Fact]
    public async Task DeserializeMessagesAsync_EmptyStream_YieldsNothing()
    {
        await foreach (var _ in MessagePackSerializer.DeserializeMessagesAsync<int>(Feed([]), Options))
        {
            Assert.Fail("empty stream must not yield");
        }
    }

    [Fact]
    public async Task DeserializeMessagesAsync_TruncatedLastMessage_Throws()
    {
        byte[] bytes = [.. MessagePackSerializer.Serialize("complete", Options), .. MessagePackSerializer.Serialize("truncated!", Options)[..^1]];
        var seen = new List<string>();
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () =>
        {
            await foreach (var message in MessagePackSerializer.DeserializeMessagesAsync<string>(Feed(bytes, 3), Options))
            {
                seen.Add(message);
            }
        });
        Assert.Equal(["complete"], seen);
    }

    [Fact]
    public async Task DeserializeMessagesAsync_PerMessageLz4Envelope_Roundtrips()
    {
        // a whole-payload envelope is one ext value, so the boundary scan covers it and
        // TryDecode applies per message
        var options = Options.WithLz4Block();
        var messages = new[] { new string('a', 5000), new string('b', 5000) };
        var bytes = messages.SelectMany(m => MessagePackSerializer.Serialize(m, options)).ToArray();

        var seen = new List<string>();
        await foreach (var message in MessagePackSerializer.DeserializeMessagesAsync<string>(Feed(bytes, 512), options))
        {
            seen.Add(message);
        }
        Assert.Equal(messages, seen);
    }

    #endregion

    #region DeserializeElementsAsync

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    [InlineData(7)]
    public async Task DeserializeElementsAsync_StreamsElements(int chunkSize)
    {
        var value = Enumerable.Range(0, 1000).Select(i => $"item{i}").ToArray();
        var bytes = MessagePackSerializer.Serialize(value, Options);

        var seen = new List<string>();
        await foreach (var element in MessagePackSerializer.DeserializeElementsAsync<string>(Feed(bytes, chunkSize), Options))
        {
            seen.Add(element);
        }
        Assert.Equal(value, seen);
    }

    [Theory]
    [InlineData(0)]      // fixarray empty
    [InlineData(15)]     // fixarray max
    [InlineData(16)]     // array16 min
    [InlineData(70000)]  // array32
    public async Task DeserializeElementsAsync_AllHeaderWidths(int count)
    {
        var value = Enumerable.Range(0, count).ToArray();
        var bytes = MessagePackSerializer.Serialize(value, Options);

        var seen = new List<int>();
        await foreach (var element in MessagePackSerializer.DeserializeElementsAsync<int>(Feed(bytes, 4096), Options))
        {
            seen.Add(element);
        }
        Assert.Equal(value, seen);
    }

    [Fact]
    public async Task DeserializeElementsAsync_Nil_YieldsNothing()
    {
        await foreach (var _ in MessagePackSerializer.DeserializeElementsAsync<int>(Feed([MessagePackCode.Nil]), Options))
        {
            Assert.Fail("nil must not yield");
        }
    }

    [Fact]
    public async Task DeserializeElementsAsync_TopLevelNotArray_Throws()
    {
        var bytes = MessagePackSerializer.Serialize("not an array", Options);
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () =>
        {
            await foreach (var _ in MessagePackSerializer.DeserializeElementsAsync<int>(Feed(bytes), Options))
            {
            }
        });
    }

    [Fact]
    public async Task DeserializeElementsAsync_MissingElements_Throws()
    {
        // array header claims 3 but only 2 elements follow
        byte[] bytes = [0x93, 1, 2];
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () =>
        {
            await foreach (var _ in MessagePackSerializer.DeserializeElementsAsync<int>(Feed(bytes), Options))
            {
            }
        });
    }

    [Fact]
    public async Task DeserializeElementsAsync_LeavesTrailingDataUnconsumed()
    {
        byte[] bytes = [.. MessagePackSerializer.Serialize(new[] { 1, 2, 3 }, Options), .. MessagePackSerializer.Serialize("tail", Options)];
        var reader = Feed(bytes, 2);

        var seen = new List<int>();
        await foreach (var element in MessagePackSerializer.DeserializeElementsAsync<int>(reader, Options))
        {
            seen.Add(element);
        }
        Assert.Equal([1, 2, 3], seen);
        Assert.Equal("tail", await MessagePackSerializer.DeserializeAsync<string>(reader, Options));
    }

    // breaking out of the enumeration leaves the iterator between a ReadAsync and its AdvanceTo; the reader must
    // still be usable afterwards (it used to fail with "reading is already in progress") and the unread rest stays
    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(2)]
    public async Task DeserializeElementsAsync_BreakingOut_HandsTheReadBack(int chunkSize)
    {
        byte[] bytes = [.. MessagePackSerializer.Serialize(new[] { 1, 2, 3 }, Options), .. MessagePackSerializer.Serialize("tail", Options)];
        var reader = Feed(bytes, chunkSize);

        var first = -1;
        await foreach (var element in MessagePackSerializer.DeserializeElementsAsync<int>(reader, Options))
        {
            first = element;
            break;
        }
        Assert.Equal(1, first);

        // the remaining elements are the next values on the reader
        Assert.Equal(2, await MessagePackSerializer.DeserializeAsync<int>(reader, Options));
        Assert.Equal(3, await MessagePackSerializer.DeserializeAsync<int>(reader, Options));
        Assert.Equal("tail", await MessagePackSerializer.DeserializeAsync<string>(reader, Options));
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(2)]
    public async Task DeserializeMessagesAsync_BreakingOut_HandsTheReadBack(int chunkSize)
    {
        var messages = new[] { "one", "two", "three" };
        var bytes = messages.SelectMany(m => MessagePackSerializer.Serialize(m, Options)).ToArray();
        var reader = Feed(bytes, chunkSize);

        var seen = new List<string>();
        await foreach (var message in MessagePackSerializer.DeserializeMessagesAsync<string>(reader, Options))
        {
            seen.Add(message);
            if (seen.Count == 2)
            {
                break;
            }
        }
        Assert.Equal(["one", "two"], seen);
        Assert.Equal("three", await MessagePackSerializer.DeserializeAsync<string>(reader, Options));
    }

    [Fact]
    public async Task DeserializeElementsAsync_ElementOverCap_Throws()
    {
        var options = Options with { MaxBufferedMessageSize = 64 };
        var bytes = MessagePackSerializer.Serialize(new[] { "small", new string('x', 1000) }, options);
        var seen = new List<string>();
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () =>
        {
            await foreach (var element in MessagePackSerializer.DeserializeElementsAsync<string>(Feed(bytes), options))
            {
                seen.Add(element);
            }
        });
        Assert.Equal(["small"], seen); // the cap is per element, so the small one got through
    }

    #endregion

    #region completed-reader fast path

    // a pipe that is written and completed before the first read deterministically
    // reports IsCompleted with all data on the first ReadAsync, so these pin the
    // single-pass shortcut (parse directly, advance by the parser's consumed count)

    [Fact]
    public async Task CompletedReader_SinglePass_RoundtripsAndLeavesTrailing()
    {
        byte[] bytes = [.. MessagePackSerializer.Serialize(new[] { 1, 2, 3 }, Options), .. MessagePackSerializer.Serialize("tail", Options)];
        var reader = await CompletedFeed(bytes);
        Assert.Equal(new[] { 1, 2, 3 }, await MessagePackSerializer.DeserializeAsync<int[]>(reader, Options));
        Assert.Equal("tail", await MessagePackSerializer.DeserializeAsync<string>(reader, Options));
    }

    [Fact]
    public async Task CompletedReader_SinglePass_Messages()
    {
        var messages = new[] { "one", "two", "three" };
        var bytes = messages.SelectMany(m => MessagePackSerializer.Serialize(m, Options)).ToArray();
        var seen = new List<string>();
        await foreach (var message in MessagePackSerializer.DeserializeMessagesAsync<string>(await CompletedFeed(bytes), Options))
        {
            seen.Add(message);
        }
        Assert.Equal(messages, seen);
    }

    [Fact]
    public async Task CompletedReader_TruncatedValue_Throws()
    {
        var bytes = MessagePackSerializer.Serialize(new string('x', 1000), Options);
        var reader = await CompletedFeed(bytes.AsSpan(0, bytes.Length - 1).ToArray());
        await Assert.ThrowsAsync<MessagePackSerializationException>(
            async () => await MessagePackSerializer.DeserializeAsync<string>(reader, Options));
    }

    [Fact]
    public async Task CompletedReader_OverCap_StillEnforced()
    {
        // the shortcut is declined when the buffered data exceeds the cap; the scan path
        // must still reject the oversized value
        var options = Options with { MaxBufferedMessageSize = 16 };
        var bytes = MessagePackSerializer.Serialize(new string('x', 1000), options);
        var reader = await CompletedFeed(bytes);
        await Assert.ThrowsAsync<MessagePackSerializationException>(
            async () => await MessagePackSerializer.DeserializeAsync<string>(reader, options));
    }

    [Fact]
    public async Task CompletedReader_LargeMultiSegment_Roundtrips()
    {
        // > one pipe segment, so the shortcut's sequence-core path runs
        var value = Enumerable.Range(0, 100_000).ToArray();
        var bytes = MessagePackSerializer.Serialize(value, Options);
        var reader = await CompletedFeed(bytes);
        Assert.Equal(value, await MessagePackSerializer.DeserializeAsync<int[]>(reader, Options));
    }

    static async Task<PipeReader> CompletedFeed(byte[] bytes)
    {
        // pauseWriterThreshold 0 = unlimited, so the whole payload lands before any read
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        await pipe.Writer.WriteAsync(bytes);
        await pipe.Writer.CompleteAsync();
        return pipe.Reader;
    }

    #endregion

    #region resume across reads

    // One large value that arrives one small segment per read. A read that consumed nothing hands back the same
    // sequence, only grown, so the scanner must continue at its saved position instead of re-deriving it from the
    // sequence start: that walk over every segment buffered so far, once per read, made one message spread over many
    // segments quadratic (DeserializeMessagesAsync/DeserializeElementsAsync dropped the position via Rebase(0);
    // 80,000 ints over 7-byte segments took 650 ms against 3 ms for DeserializeAsync, which never rebased).
    // The reader makes the already-scanned history unreachable from the start (the first segment's Next is cut) on
    // every read after the position is first saved, and relinks it for the final read, where the completed message is
    // sliced and parsed from the start. Resuming never touches the history; a walk from the start throws.
    [Theory]
    [InlineData("single")]
    [InlineData("messages")]
    [InlineData("elements")]
    public async Task IncompleteValue_ResumesScanAtSavedPosition_NoWalkFromStart(string api)
    {
        var value = Enumerable.Range(0, 10_000).ToArray();
        switch (api)
        {
            case "single":
            {
                var bytes = MessagePackSerializer.Serialize(value, Options);
                Assert.Equal(value, await MessagePackSerializer.DeserializeAsync<int[]>(new LockStepReader(bytes, 7, cutHistory: true), Options));
                break;
            }
            case "messages":
            {
                var bytes = MessagePackSerializer.Serialize(value, Options);
                var seen = new List<int[]>();
                await foreach (var message in MessagePackSerializer.DeserializeMessagesAsync<int[]>(new LockStepReader(bytes, 7, cutHistory: true), Options))
                {
                    seen.Add(message);
                }
                Assert.Equal([value], seen);
                break;
            }
            case "elements":
            {
                // one element spanning every read: the array header is consumed, then nothing until the element completes
                var bytes = MessagePackSerializer.Serialize(new[] { value }, Options);
                var seen = new List<int[]>();
                await foreach (var element in MessagePackSerializer.DeserializeElementsAsync<int[]>(new LockStepReader(bytes, 7, cutHistory: true), Options))
                {
                    seen.Add(element);
                }
                Assert.Equal([value], seen);
                break;
            }
        }
    }

    // The same for a container frame, whose boundary the processor walks: the processor is handed the message from where
    // its walk stands, sliced at a position kept from the read before, so neither it nor the serializer passes the
    // segments in front again. Reaching the walk's offset from the message's first segment on every read cost a step
    // for each buffered segment: 60 MB of empty skippable frames at 4095 bytes a read took 1.3 seconds, 480 MB under
    // a raised cap 151 seconds (and 84 seconds for 60 MB at 64 bytes a read before the walk kept a position at all).
    // 1,000 empty skippable frames in front of the frame, 7 bytes a read: the walk stands in another segment on
    // almost every read, and with the history cut any way back to it from the start throws.
    [Theory]
    [InlineData("lz4", "single")]
    [InlineData("lz4", "messages")]
    [InlineData("zstd", "single")]
    [InlineData("zstd", "messages")]
    public async Task IncompleteFrame_ResumesTheBoundaryWalkWhereItStood_NoWalkFromStart(string codec, string api)
    {
        var options = codec == "lz4" ? Options.WithLz4Frame() : Options.WithZstandardFrame();
        var value = Enumerable.Range(0, 2_000).ToArray();
        var frame = MessagePackSerializer.Serialize(value, options);
        var bytes = new byte[8 * 1_000 + frame.Length];
        for (var i = 0; i < 1_000; i++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 8), 0x184D2A50); // an empty skippable frame
        }
        frame.CopyTo(bytes, 8 * 1_000);

        if (api == "single")
        {
            Assert.Equal(value, await MessagePackSerializer.DeserializeAsync<int[]>(new LockStepReader(bytes, 7, cutHistory: true), options));
        }
        else
        {
            var seen = new List<int[]>();
            await foreach (var message in MessagePackSerializer.DeserializeMessagesAsync<int[]>(new LockStepReader(bytes, 7, cutHistory: true), options))
            {
                seen.Add(message);
            }
            Assert.Equal([value], seen);
        }
    }

    // Every ReadAsync appends exactly one segment of chunk bytes to a stable segment chain (the shape the built-in
    // Pipe and StreamPipeReader have, at a far smaller segment size), and reports completion once all bytes are out.
    sealed class LockStepReader(byte[] bytes, int chunk, bool cutHistory = false) : PipeReader
    {
        Segment? first, second, head, tail;
        int headIndex;
        int fed;
        int reads;

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var completed = fed == bytes.Length;
            if (!completed)
            {
                var length = Math.Min(chunk, bytes.Length - fed);
                var memory = bytes.AsMemory(fed, length);
                if (first is null)
                {
                    first = head = tail = new Segment(memory, 0);
                }
                else
                {
                    tail = tail!.Append(memory);
                    second ??= tail;
                }
                fed += length;
            }
            reads++;
            if (cutHistory && second is not null)
            {
                // the first read is a single segment (scanned by index), the second derives the position from the
                // start once and saves it; from the third read on the history must not be walked. The final read
                // (every byte out) is sliced and parsed from the start, so the chain is whole again.
                var cut = reads >= 3 && fed < bytes.Length;
                first!.SetNext(cut ? null : second);
            }
            var buffer = new ReadOnlySequence<byte>(head!, headIndex, tail!, tail!.Memory.Length);
            return new(new ReadResult(buffer, isCanceled: false, isCompleted: completed));
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            var segment = (Segment)consumed.GetObject()!;
            var index = consumed.GetInteger();
            if (index == segment.Memory.Length && segment.Next is Segment next)
            {
                segment = next;
                index = 0;
            }
            head = segment;
            headIndex = index;
        }

        public override bool TryRead(out ReadResult result)
        {
            result = default;
            return false;
        }

        public override void CancelPendingRead()
        {
        }

        public override void Complete(Exception? exception = null)
        {
        }

        sealed class Segment : ReadOnlySequenceSegment<byte>
        {
            public Segment(ReadOnlyMemory<byte> memory, long runningIndex)
            {
                Memory = memory;
                RunningIndex = runningIndex;
            }

            public Segment Append(ReadOnlyMemory<byte> memory)
            {
                var next = new Segment(memory, RunningIndex + Memory.Length);
                Next = next;
                return next;
            }

            public void SetNext(Segment? next) => Next = next;
        }
    }

    #endregion

    // writes concurrently with the reader (PipeWriter.WriteAsync flushes each chunk), so
    // small chunk sizes make the deserializer observe incomplete data and resume
    static PipeReader Feed(byte[] bytes, int chunkSize = int.MaxValue, bool complete = true)
    {
        var pipe = new Pipe();
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < bytes.Length; i += chunkSize)
            {
                var length = (int)Math.Min((long)chunkSize, bytes.Length - i);
                await pipe.Writer.WriteAsync(bytes.AsMemory(i, length));
            }
            if (complete)
            {
                await pipe.Writer.CompleteAsync();
            }
        });
        return pipe.Reader;
    }

    static ReadOnlySequence<byte> Chunk(byte[] bytes, int chunkSize)
    {
        var first = new Chunked(bytes.AsMemory(0, Math.Min(chunkSize, bytes.Length)));
        var last = first;
        for (var i = chunkSize; i < bytes.Length; i += chunkSize)
        {
            last = last.Append(bytes.AsMemory(i, Math.Min(chunkSize, bytes.Length - i)));
        }
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    sealed class Chunked : ReadOnlySequenceSegment<byte>
    {
        public Chunked(ReadOnlyMemory<byte> memory) => Memory = memory;

        public Chunked Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Chunked(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}
