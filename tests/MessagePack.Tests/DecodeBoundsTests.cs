using System.Runtime.InteropServices;
using MessagePack.Formatters;
using SerializerFoundation;

namespace MessagePack.Tests;

// The decode side of PrimitiveCollectionFormatters.ElementCodecs.cs, the twin of WeaveSlackTests. A decode step
// loads 16 to 144 bytes from the unread window with an unchecked load and stores whole vectors with unchecked
// stores, so it reads more bytes than the tokens it consumes and writes more elements than it decodes (the AVX2
// int32 gather stores 7 and consumes 6). What keeps that inside the buffers is three guards per step: the loop's
// remaining-element guard, the window-length test, and the fall back to the scalar reader.
// sandbox/Lean/MessagePackProofs/DecodeBounds.lean checks the arithmetic of those guards as read off the source;
// this runs the compiled loops:
//   - the payload ends exactly at an inaccessible page, so a load that reaches one byte past the window is an
//     access violation (the process dies: that is the failure signal, there is nothing to catch);
//   - the destination is followed by canary elements, so a store that reaches past it changes them.
// Every count from 1 to 200 moves each loop's tail through every offset of its block; every prefix of a payload
// is a truncated input, which must throw without reading on; flipped bytes are malformed input, which must throw
// or decode without leaving the buffers. Which tier runs is the machine's (VBMI, AVX2, SSSE3 or scalar).
public sealed unsafe class DecodeBoundsTests : IDisposable
{
    const int CanaryElements = 80; // more than the widest store (64 elements)
    const int MaxCount = 200;

    readonly GuardedMemory memory = new(MaxCount * 9 + 64);

    public void Dispose() => memory.Dispose();

    // The harness itself: the page after the window really is inaccessible, as the operating system reports it.
    // (Touching it to prove the point would end the test run.)
    [Fact]
    public void GuardPageIsInaccessible()
    {
        if (!memory.IsGuarded)
        {
            return;
        }
        Assert.Equal("no access", memory.DescribeGuardPage());
        memory.Tail(1)[0] = 1; // the last byte before it is writable
    }

    [Fact]
    public void SByte() => Check<sbyte, SByteElementCodec>(i => (sbyte)(i % 100), i => (sbyte)(-33 - i % 90), i => (sbyte)(i * 37));

    [Fact]
    public void Byte() => Check<byte, ByteElementCodec>(i => (byte)(i % 100), i => (byte)(128 + i % 100), i => (byte)(i * 37));

    [Fact]
    public void Int16() => Check<short, Int16ElementCodec>(
        i => (short)(i % 100), i => (short)(1000 + i), i => (short)(-1000 - i), i => (short)(i % 5 == 0 ? 200 : 1000 + i), i => (short)(i * 7919));

    [Fact]
    public void UInt16() => Check<ushort, UInt16ElementCodec>(
        i => (ushort)(i % 100), i => (ushort)(1000 + i), i => (ushort)(i % 5 == 0 ? 200 : 1000 + i), i => (ushort)(i * 7919));

    [Fact]
    public void Int32() => Check<int, Int32ElementCodec>(
        i => i % 100, i => 1000 + i, i => -1000 - i, i => 100_000 + i, i => -100_000 - i,
        i => i % 7 == 0 ? 5 : 1000 + i, i => i % 7 == 0 ? 1000 : 100_000 + i, i => i * 104_729);

    [Fact]
    public void UInt32() => Check<uint, UInt32ElementCodec>(
        i => (uint)(i % 100), i => (uint)(1000 + i), i => 100_000u + (uint)i, i => i % 7 == 0 ? 5u : 100_000u + (uint)i, i => (uint)i * 2_654_435_761u);

    [Fact]
    public void Int64() => Check<long, Int64ElementCodec>(
        i => i % 100, i => (1L << 40) + i, i => -(1L << 40) - i, i => i % 7 == 0 ? 5 : (1L << 40) + i, i => i * 6_364_136_223_846_793_005L);

    [Fact]
    public void UInt64() => Check<ulong, UInt64ElementCodec>(
        i => (ulong)(i % 100), i => (1UL << 40) + (ulong)i, i => i % 7 == 0 ? 5UL : (1UL << 40) + (ulong)i, i => (ulong)i * 6_364_136_223_846_793_005UL);

    [Fact]
    public void Single() => Check<float, SingleElementCodec>(i => i * 1.5f, i => -i / 3f);

    [Fact]
    public void Double() => Check<double, DoubleElementCodec>(i => i * 1.5, i => -i / 3.0);

    [Fact]
    public void Boolean() => Check<bool, BooleanElementCodec>(i => i % 3 == 0, i => true);

    void Check<T, TCodec>(params Func<int, T>[] patterns)
        where T : unmanaged
        where TCodec : struct, IElementCodec<T>
    {
        if (!memory.IsGuarded)
        {
            return; // no guard page on this platform: nothing here would tell a wild load from a good one
        }

        var random = new Random(20261127);
        foreach (var pattern in patterns)
        {
            for (int count = 1; count <= MaxCount; count++)
            {
                var values = Enumerable.Range(0, count).Select(pattern).ToArray();
                var payload = Serialize<T, TCodec>(values);

                // intact
                var (decoded, consumed) = Decode<T, TCodec>(payload, count, out var failure);
                Assert.True(failure == null, $"{typeof(T).Name}[{count}]: {failure}");
                Assert.True(consumed == payload.Length, $"{typeof(T).Name}[{count}]: consumed {consumed} of {payload.Length}");
                Assert.True(decoded.AsSpan(0, count).SequenceEqual(values), $"{typeof(T).Name}[{count}]: values differ");

                // truncated: every proper prefix, for the counts around each block size
                if (count is 1 or 3 or 8 or 9 or 16 or 17 or 33 or 64 or 71)
                {
                    for (int cut = 0; cut < payload.Length; cut++)
                    {
                        Decode<T, TCodec>(payload.AsSpan(0, cut), count, out failure);
                        Assert.True(failure is MessagePackSerializationException, $"{typeof(T).Name}[{count}] cut at {cut}: {failure?.GetType().Name ?? "no exception"}");
                    }
                }

                // malformed: one to three flipped bytes; anything but the serializer's own exception is a failure
                if (count is 16 or 17 or 33 or 71)
                {
                    var corrupted = new byte[payload.Length];
                    for (int round = 0; round < 200; round++)
                    {
                        payload.CopyTo(corrupted, 0);
                        for (int flips = random.Next(1, 4); flips > 0; flips--)
                        {
                            corrupted[random.Next(corrupted.Length)] = (byte)random.Next(256);
                        }
                        (_, consumed) = Decode<T, TCodec>(corrupted, count, out failure);
                        Assert.True(failure is null or MessagePackSerializationException, $"{typeof(T).Name}[{count}] round {round}: {failure?.GetType().Name}");
                        Assert.True(consumed <= corrupted.Length, $"{typeof(T).Name}[{count}] round {round}: consumed {consumed} of {corrupted.Length}");
                    }
                }
            }
        }
    }

    static byte[] Serialize<T, TCodec>(T[] values)
        where T : unmanaged
        where TCodec : struct, IElementCodec<T>
    {
        var backing = new byte[values.Length * 9 + 64];
        var buffer = new SpanWriteBuffer(backing);
        default(TCodec).WriteElements(ref buffer, values);
        return backing.AsSpan(0, (int)buffer.BytesWritten).ToArray();
    }

    // Decodes `count` elements from a copy of `payload` that ends at the guard page, into a destination followed by
    // canary elements. Returns the destination and the bytes consumed; `failure` is what ReadElements threw.
    (T[] Destination, int Consumed) Decode<T, TCodec>(ReadOnlySpan<byte> payload, int count, out Exception? failure)
        where T : unmanaged
        where TCodec : struct, IElementCodec<T>
    {
        var window = memory.Tail(payload.Length);
        payload.CopyTo(window);

        var destination = new T[count + CanaryElements];
        var canary = MemoryMarshal.AsBytes(destination.AsSpan(count));
        canary.Fill(0xA5);

        var buffer = new ReadOnlySpanReadBuffer(window);
        failure = null;
        try
        {
            default(TCodec).ReadElements(ref buffer, destination.AsSpan(0, count));
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        Assert.True(canary.IndexOfAnyExcept((byte)0xA5) < 0, $"{typeof(T).Name}[{count}]: a store reached past the destination");
        return (destination, payload.Length - (int)buffer.BytesRemaining);
    }

    // `capacity` bytes that end at a page with no access. Windows: VirtualAlloc / VirtualProtect. Linux and macOS:
    // mmap / mprotect. Anywhere else IsGuarded is false and the tests return without checking anything.
    sealed class GuardedMemory : IDisposable
    {
        readonly byte* block;
        readonly nuint size;
        readonly byte* guard;

        public bool IsGuarded => guard != null;

        public GuardedMemory(int capacity)
        {
            nuint page = (nuint)Environment.SystemPageSize;
            nuint dataPages = ((nuint)capacity + page - 1) / page;
            size = (dataPages + 1) * page;
            if (OperatingSystem.IsWindows())
            {
                block = (byte*)VirtualAlloc(null, size, 0x3000 /* MEM_COMMIT | MEM_RESERVE */, 0x04 /* PAGE_READWRITE */);
                if (block == null)
                {
                    throw new InvalidOperationException("VirtualAlloc failed");
                }
                if (VirtualProtect(block + dataPages * page, page, 0x01 /* PAGE_NOACCESS */, out _) == 0)
                {
                    throw new InvalidOperationException("VirtualProtect failed");
                }
                guard = block + dataPages * page;
            }
            else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                int anonymous = OperatingSystem.IsLinux() ? 0x20 : 0x1000; // MAP_ANONYMOUS
                var mapped = mmap(null, size, 0x3 /* PROT_READ | PROT_WRITE */, 0x02 /* MAP_PRIVATE */ | anonymous, -1, 0);
                if (mapped == (void*)-1)
                {
                    throw new InvalidOperationException("mmap failed");
                }
                block = (byte*)mapped;
                if (mprotect(block + dataPages * page, page, 0 /* PROT_NONE */) != 0)
                {
                    throw new InvalidOperationException("mprotect failed");
                }
                guard = block + dataPages * page;
            }
        }

        /// <summary>The last <paramref name="length"/> accessible bytes: the next byte is the guard page.</summary>
        public Span<byte> Tail(int length) => new(guard - length, length);

        /// <summary>"no access" when the operating system reports the guard page as inaccessible, else what it reports.</summary>
        public string DescribeGuardPage()
        {
            if (OperatingSystem.IsWindows())
            {
                if (VirtualQuery(guard, out var info, (nuint)sizeof(MemoryBasicInformation)) == 0)
                {
                    return "VirtualQuery failed";
                }
                return info.State == 0x1000 /* MEM_COMMIT */ && info.Protect == 0x01 /* PAGE_NOACCESS */
                    ? "no access"
                    : $"state 0x{info.State:x}, protect 0x{info.Protect:x}";
            }
            if (OperatingSystem.IsLinux())
            {
                // /proc/self/maps: "start-end perms offset dev inode path"; the guard page is a mapping of its own
                string start = ((nuint)guard).ToString("x");
                foreach (var line in File.ReadLines("/proc/self/maps"))
                {
                    if (line.StartsWith(start + "-", StringComparison.Ordinal))
                    {
                        string perms = line.Split(' ')[1];
                        return perms.StartsWith("---", StringComparison.Ordinal) ? "no access" : perms;
                    }
                }
                return "mapping not found";
            }
            return "no access"; // macOS: mprotect succeeded, and there is no cheap way to read the protection back
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MemoryBasicInformation
        {
            public void* BaseAddress;
            public void* AllocationBase;
            public uint AllocationProtect;
            public ushort PartitionId;
            public nuint RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        [DllImport("kernel32", SetLastError = true)]
        static extern nuint VirtualQuery(void* address, out MemoryBasicInformation buffer, nuint length);

        public void Dispose()
        {
            if (block == null)
            {
                return;
            }
            if (OperatingSystem.IsWindows())
            {
                VirtualFree(block, 0, 0x8000 /* MEM_RELEASE */);
            }
            else
            {
                munmap(block, size);
            }
        }

        [DllImport("kernel32", SetLastError = true)]
        static extern void* VirtualAlloc(void* address, nuint size, uint allocationType, uint protect);

        [DllImport("kernel32", SetLastError = true)]
        static extern int VirtualProtect(void* address, nuint size, uint newProtect, out uint oldProtect);

        [DllImport("kernel32", SetLastError = true)]
        static extern int VirtualFree(void* address, nuint size, uint freeType);

        [DllImport("libc", SetLastError = true)]
        static extern void* mmap(void* address, nuint length, int protection, int flags, int fd, nint offset);

        [DllImport("libc", SetLastError = true)]
        static extern int mprotect(void* address, nuint length, int protection);

        [DllImport("libc", SetLastError = true)]
        static extern int munmap(void* address, nuint length);
    }
}
