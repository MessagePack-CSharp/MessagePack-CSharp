extern alias V3;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using MessagePack;
using MessagePack.Formatters;
using RedoxData;
using SerializerFoundation;

// int[] and the 3-byte token run: a "mid" superlane between the two the int32 codec ships.
//
// Background. Int32ElementCodec gates two homogeneous runs per 16 elements - all fixint (1-byte
// tokens) and all wide (5-byte tokens, [0xce|0xd2][4B BE]) - and sends everything else through the
// scalar classify chain. Round 5 of Int32ArrayFormatterBenchmark took the all-wide run to be the
// complement of the all-fixint run, and LadderSuperlaneBenchmark names the classes in between as
// the ones the gates skip. The RE:Dox corpus (RedoxBenchmark round 2) is the counterexample: an
// index buffer holds values in 256..65535, every one a 3-byte [0xcd][2B BE] token, and mesh.json's
// indices (33,408 ints, 93% in that class, in runs of hundreds) decode at 3.3-4.1 ns/element where
// the same bytes typed ushort[] decode at 0.28 (Int16/UInt16ElementCodec have the 3-byte tiers).
// That member is most of the document's 184 us deserialize.
//
// Candidates are IElementCodec<int> structs plugged into the library's own PrimitiveArrayFormatter,
// so a row differs from the shipping formatter in the element loop and nothing else:
//   Shipping  the library (Int32ElementCodec). It had no mid lane when the MEASURED block below was
//             taken and carries MidS since the ADOPTED block.
//   Replica   the control: Int32MidLaneCodec<MidLaneNone>, a copy of the pre-adoption AVX2 tiers
//             (fixint and wide lanes, scalar fallback) with no mid lane. Before the adoption it had to
//             tie Shipping on an AVX2-only machine; it stays as the no-lane baseline. On AVX-512 VBMI
//             hardware the library runs its 512 tiers and Replica does not, so there the candidates
//             compare against Replica only.
//   MidU      + the unsigned mid lane: [0xcd][2B] tokens only, i.e. values 256..65535
//   MidS      + the sign-selected mid lane: [0xcd|0xd1][2B], i.e. -32768..-129 as well, the code
//             picked by the sign mask on write (0xcd ^ 0x1c = 0xd1) and by code bit 4 on read
// The lane is AVX2 (the tier this was measured on); a VBMI tier would be the Token3 vpermb gathers
// the short codecs already use and is not written here because it cannot run on this machine.
//   Serialize: per 16, after the fixint and wide probes fail: all 16 mid -> four 4-token vpshufb
//     stores (48 bytes); only the first 8 mid -> two stores (24 bytes) and the loop re-probes 8
//     later, which is what lets a run shorter than 16 engage. No narrowing step: each dword's low
//     two bytes shuffle straight into [code][b1][b0].
//   Deserialize: 8 tokens per 32-byte window (24 consumed): the code mask is 0xcd (or 0xcd|0xd1) at
//     bytes 0,3,..,21 = movemask 0x249249, then one vpshufb per lane widens straight into dwords.
//     MidS carries the code byte into each dword's byte 2 and sign-extends where bit 4 is set
//     (two shift pairs, an or and an and). Non-minimal encodings decode as the scalar reader decodes
//     them (0xcd with a small payload, 0xd1 with a positive one), and an int destination has no
//     overflow case, so the lane needs no payload validation.
//
// Distributions, 100,000 elements each (the predictor pitfall) except the two corpus arrays:
//   U16          256..65535 uniformly: the run the lane targets
//   S16          3-byte tokens of random sign (256..32767 or -32768..-129): MidS only
//   Index13      a period of one fixint marker and twelve uint16-class indices: the shape of
//                marine_ik.json's faces, where no 16 consecutive elements are homogeneous
//   MeshIndices  mesh.json indices (33,408), MarineFaces  marine_ik.json faces (74,087): the real arrays
//   Mixed        the eight width classes at random: the worst case for an added gate
//   Small/Large  all fixint / all 5-byte: the two shipping lanes, which the new gate sits behind
// Int32MidLaneCorpusBenchmark runs the mesh and marine_ik documents whole with the same formatters.
//
// Setup is self-verifying (every candidate byte-identical to the library and to MessagePack-CSharp
// 3.1.8, every candidate roundtrips); VerifyCandidates (--verify) sweeps run-structured random
// arrays at every length and alignment, class-boundary values, segmented input and non-minimal
// encodings against the library.
//
// MEASURED (i7-13700KF = AVX2 only, .NET 11.0.0, ShortRun x 2 runs, ns/element, run 1 / run 2;
// every cell under 3.5% standard error):
//   Deserialize    Shipping      Replica       MidU          MidS
//   U16           3.31 / 3.26   3.27 / 3.27   0.32 / 0.31   0.36 / 0.36
//   S16           3.24 / 3.27   3.29 / 3.28   3.29 / 3.30   0.38 / 0.36
//   Index13       3.13 / 3.07   3.10 / 3.10   2.51 / 2.47   2.57 / 2.57
//   MeshIndices   3.19 / 3.18   3.20 / 3.19   0.43 / 0.45   0.48 / 0.49
//   MarineFaces   3.51 / 3.34   3.45 / 3.32   2.73 / 2.82   2.81 / 2.77
//   Mixed         4.40 / 4.55   4.57 / 4.63   4.49 / 4.49   4.58 / 4.48
//   Small         1.04 / 1.01   1.02 / 1.02   1.02 / 1.01   1.02 / 1.01
//   Large         0.46 / 0.39   0.41 / 0.41   0.40 / 0.39   0.40 / 0.40
//   Serialize
//   U16           1.90 / 1.96   1.91 / 1.91   0.31 / 0.31   0.39 / 0.38
//   S16           1.92 / 1.93   1.95 / 1.95   1.92 / 1.95   0.36 / 0.38
//   Index13       1.86 / 1.85   1.85 / 1.85   1.59 / 1.57   1.66 / 1.64
//   MeshIndices   1.34 / 1.37   1.36 / 1.36   0.36 / 0.36   0.41 / 0.42
//   MarineFaces   1.55 / 1.52   1.53 / 1.55   1.38 / 1.36   1.40 / 1.37
//   Mixed         3.15 / 3.05   3.05 / 3.08   3.22 / 3.22   3.20 / 3.33
//   Small         0.38 / 0.39   0.38 / 0.39   0.38 / 0.38   0.38 / 0.38
//   Large         0.44 / 0.43   0.44 / 0.43   0.43 / 0.44   0.44 / 0.44
// Replica ties Shipping (0.96-1.03; one Large deserialize cell read 1.13 in run 1 and 0.97 in
// run 2), so the copy is a fair control. Against it:
//   - the targeted run: deserialize 10x (U16) and 7x (the real mesh indices, 2,348 of which are
//     fixint and uint8), serialize 6x and 3.8x;
//   - MidS over MidU: 0.04-0.07 ns/element dearer on unsigned runs (the sign select), and the only
//     one that moves S16 (9x deserialize, 5x serialize), which MidU leaves on the scalar chain;
//   - interrupted runs (Index13, the real marine_ik faces): deserialize 0.79-0.85, serialize
//     0.85-0.92. The 8-wide step engages inside the twelve-index stretches, but every chunk of 16
//     holding a marker still goes scalar, and the scalar decode is the 2.5-2.8 ns that remains;
//   - Mixed, the added gate's worst case: serialize 1.05-1.08, deserialize 0.97-1.00 (tie);
//   - Small and Large: unchanged (0.97-1.03).
// Whole documents (Int32MidLaneCorpusBenchmark, concurrent GC off, 15 iterations, us/op):
//   mesh        deserialize 215 / 217 / 122 / 124 (x0.57)   serialize 168 / 166 / 135 / 137 (x0.80)
//               (two runs agreed within 1%; the saving is the member's: 33,408 x 2.8 ns = 93 us)
//   marine_ik   deserialize 1045 / 1046 / 1001 / 1050       serialize 701 / 708 / 687 / 696
//               (one run, StdDev 40-60 us on deserialize: no difference to report; faces would give
//               about 48 us and 13 us)
// GC pitfall found on the way: under the default concurrent GC the same mesh rows do not measure the
// codec. Shipping holds 170-180 us per iteration while the candidates swing between 83 and 264 us
// (means 106-201 us over three runs, MValue 3.1). Each call allocates three LOH arrays; turning the
// background GC off is what removes the swing (StdDev 1-4 us), so the reading is that once the decode
// stops dominating, the wait on a background gen2 GC does. The GC setting moves absolute levels too:
// marine_ik's deserialize read 2,240 us in this class under concurrent GC, 1,045 us without it, and
// 1,080 us in RedoxBenchmark under concurrent GC (which keeps five payloads alive in the LOH;
// presumably a larger gen2 budget). Compare within the class only.
//
// DECISION (neuecc, 2026-11-25): adopt MidS. Implemented in Int32ElementCodec as IsMid8 / EmitMid8 /
// TryDecodeMid8: serialize in the 256 tier and, through the lower and upper halves of its vector, in
// the 512 tier; deserialize after the wide gate in the AVX2 branch and in the VBMI branch.
//
// ADOPTED, re-measured with the lane in the library (same machine, one ShortRun, ns/element,
// Shipping | Replica | MidU | MidS):
//   Deserialize   U16 0.37 | 3.35 | 0.32 | 0.36        S16 0.38 | 3.29 | 3.32 | 0.37
//                 Index13 2.60 | 3.11 | 2.47 | 2.55    MeshIndices 0.49 | 3.23 | 0.46 | 0.50
//                 MarineFaces 2.79 | 3.35 | 2.91 | 2.78   Mixed 4.65 | 4.64 | 4.52 | 4.57
//                 Small 1.02 | 1.03 | 1.03 | 1.04      Large 0.41 | 0.39 | 0.40 | 0.41
//   Serialize     U16 0.37 | 1.88 | 0.31 | 0.37        S16 0.38 | 1.93 | 1.96 | 0.38
//                 Index13 1.60 | 1.82 | 1.58 | 1.64    MeshIndices 0.41 | 1.36 | 0.36 | 0.42
//                 MarineFaces 1.46 | 1.62 | 1.31 | 1.41   Mixed 3.12 | 3.10 | 3.23 | 3.20
//                 Small 0.39 | 0.38 | 0.38 | 0.38      Large 0.44 | 0.44 | 0.43 | 0.44
//   documents (concurrent GC off, 15 iterations, us/op)
//                 mesh deserialize 124 | 219 | 123 | 123, serialize 135 | 167 | 135 | 138
//                 marine_ik deserialize 999 | 1028 | 989 | 968, serialize 697 | 703 | 694 | 691
// Shipping now reads as MidS in every cell, and Mixed serialize landed at 1.01 of Replica in this run
// (1.03-1.04 for the bench-local candidates).
// NOT RUN: the 512-tier and VBMI-branch call sites. This machine has no AVX-512, so those few lines
// of glue around the AVX2 helpers have never executed; run the test suite on AVX-512 hardware (the
// lane tests are Int32Array_MidChunkEdges, the "mid"/"index" rows of the Int32 theories and
// WeaveSlackTests.Int32MidRunEndsARegion; they passed here on the default tier, DOTNET_EnableAVX2=0
// and DOTNET_EnableHWIntrinsic=0).
//
// CAUTION, found after the adoption: RedoxBenchmark runs under the default concurrent GC, and there
// the mesh document's deserialize went UP, 184 -> 506 us for V4 array (526 for V4 map; Nerdbank
// unchanged at 318 / 332), while its serialize went down, 84.8 -> 54.4 us. The same rows with
// [GcConcurrent(false)] read 137 / 135 us against Nerdbank's 381 / 385, so the decode is as fast as
// measured above and the 506 is GC time, the pitfall above at full size (three LOH arrays per call;
// the reading is that they wait on a background gen2 GC). marine_ik did not move (1050 us, was 1076).
// Resolved by the user's decision the same day: RedoxBenchmark is pinned to [GcConcurrent(false)] and
// re-measured whole (its round 3, which also records what that setting costs the serialize rows).
//
// Still open: a VBMI tier of its own (the Token3 vpermb gathers) and a 128-bit one; whether
// UInt32/Int64/UInt64ElementCodec, which gate the same two classes, get the lane too (not measured);
// the 2-byte class (128..255, -128..-33); and the per-element scalar decode behind every lane, which
// is what Index13 still pays.
//
// Usage:
//   dotnet run -c Release -- --verify
//   dotnet run -c Release -- --filter *Int32MidLaneBenchmark* --no-disasm
//   dotnet run -c Release -- --filter *Int32MidLaneCorpus* --no-disasm --iterations=15
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class Int32MidLaneBenchmark
{
    public const int N = 100_000;

    [Params("U16", "S16", "Index13", "MeshIndices", "MarineFaces", "Mixed", "Small", "Large")]
    public string Dist = "U16";

    int[] data = default!;
    byte[] payload = default!;
    MessagePackSerializerOptions replica = default!;
    MessagePackSerializerOptions midU = default!;
    MessagePackSerializerOptions midS = default!;

    public int Length => data.Length;

    [GlobalSetup]
    public void Setup()
    {
        data = CreateData(Dist);
        replica = Int32MidLane.Options<MidLaneNone>(out _);
        midU = Int32MidLane.Options<MidLaneUnsigned>(out _);
        midS = Int32MidLane.Options<MidLaneSigned>(out _);

        payload = MessagePackSerializer.Serialize(data);
        var oracle = V3::MessagePack.MessagePackSerializer.Serialize(data);
        if (!payload.AsSpan().SequenceEqual(oracle)) throw new InvalidOperationException($"verify failed ({Dist}): library bytes vs oracle");
        foreach (var (name, options) in new[] { ("Replica", replica), ("MidU", midU), ("MidS", midS) })
        {
            if (!MessagePackSerializer.Serialize(data, options).AsSpan().SequenceEqual(payload)) throw new InvalidOperationException($"verify failed ({Dist}): {name} bytes");
            if (!MessagePackSerializer.Deserialize<int[]>(payload, options)!.AsSpan().SequenceEqual(data)) throw new InvalidOperationException($"verify failed ({Dist}): {name} roundtrip");
        }
    }

    public static int[] CreateData(string dist)
    {
        if (dist == "MeshIndices") return LoadCorpusArray("mesh.json", "indices");
        if (dist == "MarineFaces") return LoadCorpusArray("marine_ik.json", "faces");

        var rand = new System.Random(42);
        var data = new int[N];
        for (int i = 0; i < N; i++)
        {
            data[i] = dist switch
            {
                "U16" => rand.Next(256, 65536),
                "S16" => rand.Next(2) == 0 ? rand.Next(256, 32768) : rand.Next(-32768, -128),
                "Index13" => i % 13 == 0 ? 41 : rand.Next(256, 9000),
                "Small" => rand.Next(-32, 128),
                "Large" => rand.Next(2) == 0 ? rand.Next(65536, int.MaxValue) : rand.Next(int.MinValue, -32768),
                _ => rand.Next(8) switch
                {
                    0 => rand.Next(0, 128),
                    1 => rand.Next(-32, 0),
                    2 => rand.Next(128, 256),
                    3 => rand.Next(-128, -32),
                    4 => rand.Next(256, 65536),
                    5 => rand.Next(-32768, -128),
                    6 => rand.Next(65536, int.MaxValue),
                    _ => rand.Next(int.MinValue, -32768),
                },
            };
        }
        return data;
    }

    // the longest array-valued member of that name in a RE:Dox corpus document
    static int[] LoadCorpusArray(string fileName, string member)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(RedoxDataFiles.Locate(fileName)));
        JsonElement best = default;
        Find(doc.RootElement);
        if (best.ValueKind != JsonValueKind.Array) throw new InvalidOperationException($"{fileName} has no array member '{member}'");
        var result = new int[best.GetArrayLength()];
        int n = 0;
        foreach (var e in best.EnumerateArray()) result[n++] = e.GetInt32();
        return result;

        void Find(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in e.EnumerateObject())
                {
                    if (p.NameEquals(member) && p.Value.ValueKind == JsonValueKind.Array
                        && (best.ValueKind != JsonValueKind.Array || p.Value.GetArrayLength() > best.GetArrayLength()))
                    {
                        best = p.Value;
                    }
                    Find(p.Value);
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in e.EnumerateArray())
                {
                    if (x.ValueKind is JsonValueKind.Object or JsonValueKind.Array) Find(x);
                }
            }
        }
    }

    [BenchmarkCategory("Serialize"), Benchmark(Baseline = true)]
    public byte[] SerializeShipping() => MessagePackSerializer.Serialize(data);

    [BenchmarkCategory("Serialize"), Benchmark]
    public byte[] SerializeReplica() => MessagePackSerializer.Serialize(data, replica);

    [BenchmarkCategory("Serialize"), Benchmark]
    public byte[] SerializeMidU() => MessagePackSerializer.Serialize(data, midU);

    [BenchmarkCategory("Serialize"), Benchmark]
    public byte[] SerializeMidS() => MessagePackSerializer.Serialize(data, midS);

    [BenchmarkCategory("Deserialize"), Benchmark(Baseline = true)]
    public int[] DeserializeShipping() => MessagePackSerializer.Deserialize<int[]>(payload)!;

    [BenchmarkCategory("Deserialize"), Benchmark]
    public int[] DeserializeReplica() => MessagePackSerializer.Deserialize<int[]>(payload, replica)!;

    [BenchmarkCategory("Deserialize"), Benchmark]
    public int[] DeserializeMidU() => MessagePackSerializer.Deserialize<int[]>(payload, midU)!;

    [BenchmarkCategory("Deserialize"), Benchmark]
    public int[] DeserializeMidS() => MessagePackSerializer.Deserialize<int[]>(payload, midS)!;

    /// <summary>--verify: every candidate against the library over lengths, alignments, class boundaries,
    /// segmented input and non-minimal encodings. Throws on the first disagreement.</summary>
    public static void VerifyCandidates()
    {
        var candidates = new[]
        {
            ("Replica", Int32MidLane.Options<MidLaneNone>(out _)),
            ("MidU", Int32MidLane.Options<MidLaneUnsigned>(out _)),
            ("MidS", Int32MidLane.Options<MidLaneSigned>(out _)),
        };
        int[] edge = [0, 1, -1, 127, 128, 255, 256, 257, 32767, 32768, 65535, 65536, -32, -33, -128, -129, -32768, -32769, int.MaxValue, int.MinValue];
        var rand = new System.Random(20261125);

        // run-structured arrays: a random class for a random run length, so every gate meets its
        // class starting and ending at every offset of the 16-element stride
        for (int iter = 0; iter < 6000; iter++)
        {
            int n = iter < 300 ? iter : rand.Next(0, 600);
            var arr = new int[n];
            int p = 0;
            while (p < n)
            {
                int cls = rand.Next(9);
                for (int run = rand.Next(1, 48); run > 0 && p < n; run--, p++)
                {
                    arr[p] = cls switch
                    {
                        0 => edge[rand.Next(edge.Length)],
                        1 => rand.Next(256, 65536),
                        2 => rand.Next(-32768, -128),
                        3 => rand.Next(-32, 128),
                        4 => rand.Next(128, 256),
                        5 => rand.Next(-128, -32),
                        6 => rand.Next(65536, int.MaxValue),
                        7 => rand.Next(int.MinValue, -32768),
                        _ => rand.Next(2) == 0 ? rand.Next(256, 65536) : rand.Next(-32768, -128),
                    };
                }
            }

            var expected = MessagePackSerializer.Serialize(arr);
            // split points for the segmented read: short windows must hand over to the scalar reader
            int cut1 = expected.Length == 0 ? 0 : rand.Next(0, expected.Length + 1);
            int cut2 = rand.Next(cut1, expected.Length + 1);
            var segmented = Segmented(expected, cut1, cut2);
            foreach (var (name, options) in candidates)
            {
                if (!MessagePackSerializer.Serialize(arr, options).AsSpan().SequenceEqual(expected)) throw new InvalidOperationException($"{name}: bytes differ (n={n}, iter={iter})");
                if (!MessagePackSerializer.Deserialize<int[]>(expected, options)!.AsSpan().SequenceEqual(arr)) throw new InvalidOperationException($"{name}: roundtrip differs (n={n}, iter={iter})");
                if (!MessagePackSerializer.Deserialize<int[]>(segmented, options)!.AsSpan().SequenceEqual(arr)) throw new InvalidOperationException($"{name}: segmented roundtrip differs (n={n}, iter={iter}, cuts {cut1}/{cut2})");
            }
        }

        // hand-built payloads with non-minimal tokens: whatever the library reads, the candidates read
        for (int iter = 0; iter < 3000; iter++)
        {
            int n = rand.Next(0, 300);
            var bytes = new List<byte>();
            if (n < 16) bytes.Add((byte)(0x90 | n));
            else { bytes.Add(0xdc); bytes.Add((byte)(n >> 8)); bytes.Add((byte)n); }
            int p = 0;
            while (p < n)
            {
                int kind = rand.Next(7);
                for (int run = rand.Next(1, 40); run > 0 && p < n; run--, p++)
                {
                    switch (kind)
                    {
                        case 0: bytes.Add(0xcd); bytes.Add((byte)rand.Next(256)); bytes.Add((byte)rand.Next(256)); break; // uint16, any payload
                        case 1: bytes.Add(0xd1); bytes.Add((byte)rand.Next(256)); bytes.Add((byte)rand.Next(256)); break; // int16, any payload
                        case 2: bytes.Add(0xcd); bytes.Add(0); bytes.Add((byte)rand.Next(256)); break;                    // uint16 holding a byte
                        case 3: bytes.Add((byte)(rand.Next(2) == 0 ? rand.Next(0, 128) : rand.Next(0xe0, 256))); break;   // fixint
                        case 4: bytes.Add(0xcc); bytes.Add((byte)rand.Next(256)); break;                                  // uint8
                        case 5: bytes.Add(0xd0); bytes.Add((byte)rand.Next(256)); break;                                  // int8
                        default:
                            bytes.Add(rand.Next(2) == 0 ? (byte)0xcd : (byte)0xd1);
                            bytes.Add((byte)rand.Next(256));
                            bytes.Add((byte)rand.Next(256));
                            break;
                    }
                }
            }

            var crafted = bytes.ToArray();
            var expected = MessagePackSerializer.Deserialize<int[]>(crafted)!;
            foreach (var (name, options) in candidates)
            {
                if (!MessagePackSerializer.Deserialize<int[]>(crafted, options)!.AsSpan().SequenceEqual(expected)) throw new InvalidOperationException($"{name}: non-minimal payload differs (n={n}, iter={iter})");
            }
        }
    }

    static ReadOnlySequence<byte> Segmented(byte[] bytes, int cut1, int cut2)
    {
        var first = new Segment(bytes.AsMemory(0, cut1), 0);
        var second = new Segment(bytes.AsMemory(cut1, cut2 - cut1), cut1);
        var third = new Segment(bytes.AsMemory(cut2), cut2);
        first.Link(second);
        second.Link(third);
        return new ReadOnlySequence<byte>(first, 0, third, third.Memory.Length);
    }

    sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public void Link(Segment next) => Next = next;
    }
}

/// <summary>The mesh and marine_ik documents of the RE:Dox corpus, whole, with the int[] members routed
/// through the same candidate formatters (every other member takes the library's path in all rows).
/// Concurrent GC is off: these documents allocate LOH arrays on every call, and with a background gen2 GC
/// in play the rows measure the wait on it rather than the decode (see the header's GC pitfall).</summary>
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[GcConcurrent(false)]
[GenericTypeArguments(typeof(Mesh), typeof(Mesh.Root))]
[GenericTypeArguments(typeof(MarineIk), typeof(MarineIk.Root))]
public class Int32MidLaneCorpusBenchmark<TDataset, TRoot>
    where TDataset : IRedoxDataset
{
    TRoot root = default!;
    byte[] payload = default!;
    MessagePackSerializerOptions replica = default!;
    MessagePackSerializerOptions midU = default!;
    MessagePackSerializerOptions midS = default!;

    [GlobalSetup]
    public void Setup()
    {
        var json = File.ReadAllBytes(RedoxDataFiles.Locate(TDataset.FileName));
        root = JsonSerializer.Deserialize<TRoot>(json) ?? throw new InvalidOperationException($"{TDataset.FileName}: System.Text.Json produced null");
        payload = MessagePackSerializer.Serialize(root);

        replica = Int32MidLane.Options<MidLaneNone>(out var replicaFactory);
        midU = Int32MidLane.Options<MidLaneUnsigned>(out var midUFactory);
        midS = Int32MidLane.Options<MidLaneSigned>(out var midSFactory);
        foreach (var (name, options) in new[] { ("Replica", replica), ("MidU", midU), ("MidS", midS) })
        {
            if (!MessagePackSerializer.Serialize(root, options).AsSpan().SequenceEqual(payload)) throw new InvalidOperationException($"verify failed ({TDataset.FileName}): {name} bytes");
            var back = MessagePackSerializer.Deserialize<TRoot>(payload, options);
            if (!MessagePackSerializer.Serialize(back).AsSpan().SequenceEqual(payload)) throw new InvalidOperationException($"verify failed ({TDataset.FileName}): {name} roundtrip");
        }

        // the rows mean nothing unless the document's int[] members really resolve to the candidates
        if (replicaFactory.Created == 0 || midUFactory.Created == 0 || midSFactory.Created == 0) throw new InvalidOperationException($"verify failed ({TDataset.FileName}): the candidate int[] formatter was never requested");
    }

    [BenchmarkCategory("Serialize"), Benchmark(Baseline = true)]
    public byte[] SerializeShipping() => MessagePackSerializer.Serialize(root);

    [BenchmarkCategory("Serialize"), Benchmark]
    public byte[] SerializeReplica() => MessagePackSerializer.Serialize(root, replica);

    [BenchmarkCategory("Serialize"), Benchmark]
    public byte[] SerializeMidU() => MessagePackSerializer.Serialize(root, midU);

    [BenchmarkCategory("Serialize"), Benchmark]
    public byte[] SerializeMidS() => MessagePackSerializer.Serialize(root, midS);

    [BenchmarkCategory("Deserialize"), Benchmark(Baseline = true)]
    public TRoot DeserializeShipping() => MessagePackSerializer.Deserialize<TRoot>(payload)!;

    [BenchmarkCategory("Deserialize"), Benchmark]
    public TRoot DeserializeReplica() => MessagePackSerializer.Deserialize<TRoot>(payload, replica)!;

    [BenchmarkCategory("Deserialize"), Benchmark]
    public TRoot DeserializeMidU() => MessagePackSerializer.Deserialize<TRoot>(payload, midU)!;

    [BenchmarkCategory("Deserialize"), Benchmark]
    public TRoot DeserializeMidS() => MessagePackSerializer.Deserialize<TRoot>(payload, midS)!;
}

internal static class Int32MidLane
{
    /// <summary>The default factory chain with int[] claimed first by <see cref="Int32MidLaneCodec{TMode}"/>.</summary>
    public static MessagePackSerializerOptions Options<TMode>(out Int32MidLaneFactory<TMode> factory)
        where TMode : struct, IMidLaneMode
    {
        factory = new Int32MidLaneFactory<TMode>();
        return new MessagePackSerializerOptions(new MessagePackFormatterResolver([factory, MessagePackFormatterFactory.Default]));
    }
}

internal sealed partial class Int32MidLaneFactory<TMode> : MessagePackFormatterFactory
    where TMode : struct, IMidLaneMode
{
    /// <summary>How many int[] formatters this factory handed out.</summary>
    public int Created;

    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
    {
        if (type != typeof(int[])) return null;
        Created++;
        return new PrimitiveArrayFormatter<TWriteBuffer, TReadBuffer, int, Int32MidLaneCodec<TMode>>();
    }
}

internal interface IMidLaneMode
{
    /// <summary>0 = no mid lane (the control), 1 = [0xcd] tokens only, 2 = [0xcd|0xd1] sign-selected.</summary>
    static abstract int Lane { get; }
}

internal readonly struct MidLaneNone : IMidLaneMode
{
    public static int Lane => 0;
}

internal readonly struct MidLaneUnsigned : IMidLaneMode
{
    public static int Lane => 1;
}

internal readonly struct MidLaneSigned : IMidLaneMode
{
    public static int Lane => 2;
}

internal static class MidLaneTables
{
    const byte Z = 0x80; // pshufb-zeroed slot
    const byte S = 0xcd; // MessagePackCode.UInt16

    // the shipping wide-lane tables, copied because WeaveTables is file-local to the codecs
    public static readonly Vector256<byte> Token5WeaveIndices256 = Vector256.Create(
        Z, 3, 2, 1, 0, Z, 7, 6, 5, 4, Z, 11, 10, 9, 8, Z,
        7, 6, 5, 4, Z, 11, 10, 9, 8, Z, 15, 14, 13, 12, Z, Z);
    public static readonly Vector256<byte> IntCode256 = Vector256.Create(
        (byte)0, Z, Z, Z, Z, 4, Z, Z, Z, Z, 8, Z, Z, Z, Z, 12,
        Z, Z, Z, Z, 8, Z, Z, Z, Z, 12, Z, Z, Z, Z, Z, Z);
    public static readonly Vector256<byte> Token5DecodeShuffle256 = Vector256.Create(
        (byte)4, 3, 2, 1, 9, 8, 7, 6, 14, 13, 12, 11, Z, Z, Z, Z,
        3, 2, 1, 0, 8, 7, 6, 5, 13, 12, 11, 10, Z, Z, Z, Z);

    // serialize, per 128-bit lane: 4 dwords -> 4 tokens [code][b1][b0] in bytes 0-11, bytes 12-15 zero
    // (the next store, 12 bytes on, overwrites them)
    public static readonly Vector256<byte> WeavePayload256 = Vector256.Create(
        Z, 1, 0, Z, 5, 4, Z, 9, 8, Z, 13, 12, Z, Z, Z, Z,
        Z, 1, 0, Z, 5, 4, Z, 9, 8, Z, 13, 12, Z, Z, Z, Z);

    // scatters each sign-selected code dword's low byte into its token's code slot
    public static readonly Vector256<byte> WeaveCode256 = Vector256.Create(
        (byte)0, Z, Z, 4, Z, Z, 8, Z, Z, 12, Z, Z, Z, Z, Z, Z,
        0, Z, Z, 4, Z, Z, 8, Z, Z, 12, Z, Z, Z, Z, Z, Z);

    public static readonly Vector256<byte> UnsignedCode256 = Vector256.Create(
        S, 0, 0, S, 0, 0, S, 0, 0, S, 0, 0, 0, 0, 0, 0,
        S, 0, 0, S, 0, 0, S, 0, 0, S, 0, 0, 0, 0, 0, 0);

    // deserialize, per lane: 4 tokens in lane bytes 0-11 -> 4 little-endian dwords [b0][b1][0][0]
    public static readonly Vector256<byte> DecodeUnsigned256 = Vector256.Create(
        (byte)2, 1, Z, Z, 5, 4, Z, Z, 8, 7, Z, Z, 11, 10, Z, Z,
        2, 1, Z, Z, 5, 4, Z, Z, 8, 7, Z, Z, 11, 10, Z, Z);

    // the same with the token's code byte carried into byte 2, for the sign select
    public static readonly Vector256<byte> DecodeWithCode256 = Vector256.Create(
        (byte)2, 1, 0, Z, 5, 4, 3, Z, 8, 7, 6, Z, 11, 10, 9, Z,
        2, 1, 0, Z, 5, 4, 3, Z, 8, 7, 6, Z, 11, 10, 9, Z);
}

/// <summary>
/// The shipping <see cref="Int32ElementCodec"/> AVX2 tiers (fixint and wide superlanes, region-scalar
/// fallback) plus, by <typeparamref name="TMode"/>, a superlane for runs of 3-byte tokens. Bench-local:
/// hardware without AVX2 takes the scalar loops.
/// </summary>
internal readonly struct Int32MidLaneCodec<TMode> : IElementCodec<int>
    where TMode : struct, IMidLaneMode
{
    const int SerializeRegionElements = 4096;

    public void WriteElements<TWriteBuffer>(ref TWriteBuffer buffer, ReadOnlySpan<int> source)
        where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    {
        ref int src = ref MemoryMarshal.GetReference(source);
        int length = source.Length;

        int i = 0;
        while (i < length)
        {
            int regionEnd = i + Math.Min(length - i, SerializeRegionElements);
            // the mid lane's last store ends 4 bytes past its 12-byte run and so stays inside the
            // 5 bytes/element the region reserves; the slack is the wide weave's, as shipped
            ref byte d = ref buffer.GetReference(((regionEnd - i) * MessagePack.MessagePackPrimitives.MaxInt32Length) + WeaveSlack.Token5Avx2);
            int written = 0;
            if (Avx2.IsSupported)
            {
                while (regionEnd - i >= 16)
                {
                    var a = Vector256.LoadUnsafe(ref src, (nuint)i);
                    var b = Vector256.LoadUnsafe(ref src, (nuint)(i + 8));
                    var loFix = (a + Vector256.Create(32)).AsUInt32();
                    var hiFix = (b + Vector256.Create(32)).AsUInt32();
                    if (Vector256.LessThanOrEqualAll(Vector256.Max(loFix, hiFix), Vector256.Create(159u)))
                    {
                        var packed = Vector256.Narrow(a, b);
                        Vector256.Narrow(packed, packed).GetLower().AsByte().StoreUnsafe(ref Unsafe.Add(ref d, written));
                        written += 16;
                        i += 16;
                    }
                    else if (Vector256.GreaterThanOrEqualAll(
                        Vector256.Min((a + Vector256.Create(32768)).AsUInt32(), (b + Vector256.Create(32768)).AsUInt32()),
                        Vector256.Create(98304u)))
                    {
                        var p0 = Avx2.Permute4x64(a.AsUInt64(), 0b10_01_01_00).AsInt32();
                        var p1 = Avx2.Permute4x64(Vector256.LoadUnsafe(ref src, (nuint)(i + 4)).AsUInt64(), 0b11_10_10_01).AsInt32();
                        var p2 = Avx2.Permute4x64(b.AsUInt64(), 0b11_10_10_01).AsInt32();
                        WeaveWide6(p0).StoreUnsafe(ref Unsafe.Add(ref d, written));
                        WeaveWide6(p1).StoreUnsafe(ref Unsafe.Add(ref d, written + 30));
                        WeaveWide6(p2).StoreUnsafe(ref Unsafe.Add(ref d, written + WeaveSlack.Token5Avx2LastStore));
                        written += 80;
                        i += 16;
                    }
                    else if (TMode.Lane != 0 && IsMid(a))
                    {
                        // 8 or 16 tokens of [code][2B BE]; after an 8 the loop re-probes from the
                        // middle, so a run that starts or ends inside the 16 still engages
                        EmitMid8(a, ref Unsafe.Add(ref d, written));
                        if (IsMid(b))
                        {
                            EmitMid8(b, ref Unsafe.Add(ref d, written + 24));
                            written += 48;
                            i += 16;
                        }
                        else
                        {
                            written += 24;
                            i += 8;
                        }
                    }
                    else
                    {
                        int end = i + 16;
                        for (; i < end; i++)
                        {
                            written += MessagePack.MessagePackPrimitives.UnsafeWriteInt32(ref Unsafe.Add(ref d, written), Unsafe.Add(ref src, i));
                        }
                    }
                }
            }
            for (; i < regionEnd; i++)
            {
                written += MessagePack.MessagePackPrimitives.UnsafeWriteInt32(ref Unsafe.Add(ref d, written), Unsafe.Add(ref src, i));
            }
            buffer.Advance(written);
        }
    }

    /// <summary>All 8 elements encode as a 3-byte token: 256..65535, and for the signed lane -32768..-129 too.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool IsMid(Vector256<int> v)
    {
        if (TMode.Lane == 1)
        {
            return Vector256.LessThanOrEqualAll((v - Vector256.Create(256)).AsUInt32(), Vector256.Create(65279u));
        }

        // inside [-32768, 65535] and outside [-128, 255]
        return Vector256.LessThanOrEqualAll((v + Vector256.Create(32768)).AsUInt32(), Vector256.Create(98303u))
            && Vector256.GreaterThanOrEqualAll((v + Vector256.Create(128)).AsUInt32(), Vector256.Create(384u));
    }

    /// <summary>8 dwords to 8 tokens (24 bytes) in two 16-byte stores; the second ends 4 zero bytes past the run.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void EmitMid8(Vector256<int> v, ref byte d)
    {
        Vector256<byte> tokens;
        if (TMode.Lane == 1)
        {
            tokens = Avx2.Shuffle(v.AsByte(), MidLaneTables.WeavePayload256) | MidLaneTables.UnsignedCode256;
        }
        else
        {
            // 0xcd ^ 0x1c = 0xd1: the sign mask picks uint16 or int16, never a ternary
            var codes = (Vector256.Create(0x000000cd) ^ (Vector256.ShiftRightArithmetic(v, 31) & Vector256.Create(0x0000001c))).AsByte();
            tokens = Avx2.Shuffle(v.AsByte(), MidLaneTables.WeavePayload256) | Avx2.Shuffle(codes, MidLaneTables.WeaveCode256);
        }
        tokens.GetLower().StoreUnsafe(ref d);
        tokens.GetUpper().StoreUnsafe(ref Unsafe.Add(ref d, 12));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static Vector256<byte> WeaveWide6(Vector256<int> permuted)
    {
        var codes = (Vector256.Create(0x000000ce) ^ (Vector256.ShiftRightArithmetic(permuted, 31) & Vector256.Create(0x0000001c))).AsByte();
        return Avx2.Shuffle(permuted.AsByte(), MidLaneTables.Token5WeaveIndices256) | Avx2.Shuffle(codes, MidLaneTables.IntCode256);
    }

    public void ReadElements<TReadBuffer>(ref TReadBuffer buffer, Span<int> destination)
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        ref int dst = ref MemoryMarshal.GetReference(destination);
        int count = destination.Length;

        int i = 0;
        if (Avx2.IsSupported)
        {
            while (count - i >= 16)
            {
                var window = buffer.GetUnreadSpan();
                if (window.Length >= 16)
                {
                    ref byte w0 = ref MemoryMarshal.GetReference(window);
                    var codes = Vector128.LoadUnsafe(ref w0);
                    var biased = codes + Vector128.Create((byte)0x20);
                    if (Vector128.LessThanOrEqualAll(biased, Vector128.Create((byte)0x9f)))
                    {
                        var s = Avx2.ConvertToVector256Int16(codes.AsSByte());
                        Avx2.ConvertToVector256Int32(s.GetLower()).StoreUnsafe(ref dst, (nuint)i);
                        Avx2.ConvertToVector256Int32(s.GetUpper()).StoreUnsafe(ref dst, (nuint)(i + 8));
                        buffer.Advance(16);
                        i += 16;
                        continue;
                    }

                    if (window.Length >= 32)
                    {
                        var w = Vector256.LoadUnsafe(ref w0);
                        uint ce = Vector256.Equals(w, Vector256.Create(MessagePackCode.UInt32)).ExtractMostSignificantBits();
                        uint d2 = Vector256.Equals(w, Vector256.Create(MessagePackCode.Int32)).ExtractMostSignificantBits();
                        uint msb = w.ExtractMostSignificantBits();
                        if (((ce | d2) & 0x2108421u) == 0x2108421u && (((ce & 0x2108421u) << 1) & msb) == 0)
                        {
                            var shuffled = Avx2.Shuffle(w, MidLaneTables.Token5DecodeShuffle256);
                            shuffled.GetLower().StoreUnsafe(ref Unsafe.As<int, byte>(ref dst), (nuint)i * 4);
                            shuffled.GetUpper().StoreUnsafe(ref Unsafe.As<int, byte>(ref dst), ((nuint)i * 4) + 12);
                            buffer.Advance(30);
                            i += 6;
                            continue;
                        }

                        if (TMode.Lane != 0)
                        {
                            // 8 tokens of [code][2B BE] = 24 bytes: a code at every third byte from 0
                            // to 21. Position 0 is a token start and each code fixes the next start,
                            // so the mask alone proves the layout.
                            uint mid = Vector256.Equals(w, Vector256.Create((byte)0xcd)).ExtractMostSignificantBits();
                            if (TMode.Lane == 2)
                            {
                                mid |= Vector256.Equals(w, Vector256.Create((byte)0xd1)).ExtractMostSignificantBits();
                            }

                            if ((mid & 0x249249u) == 0x249249u)
                            {
                                // lanes = window bytes 0-15 and 12-27: tokens 0-3 and 4-7 at lane bytes 0-11
                                var lanes = Vector256.Create(w.GetLower(), Vector128.LoadUnsafe(ref w0, 12));
                                if (TMode.Lane == 1)
                                {
                                    Avx2.Shuffle(lanes, MidLaneTables.DecodeUnsigned256).AsInt32().StoreUnsafe(ref dst, (nuint)i);
                                }
                                else
                                {
                                    // dword = b0 | b1 << 8 | code << 16. Bit 4 of the code tells 0xd1
                                    // from 0xcd; an int16 keeps its sign extension, a uint16 its low word.
                                    var dw = Avx2.Shuffle(lanes, MidLaneTables.DecodeWithCode256).AsInt32();
                                    var signExtended = Vector256.ShiftRightArithmetic(Vector256.ShiftLeft(dw, 16), 16);
                                    var isInt16 = Vector256.ShiftRightArithmetic(Vector256.ShiftLeft(dw, 11), 31);
                                    (signExtended & (isInt16 | Vector256.Create(0x0000ffff))).StoreUnsafe(ref dst, (nuint)i);
                                }
                                buffer.Advance(24);
                                i += 8;
                                continue;
                            }
                        }
                    }
                }

                // mixed chunk or short window: scalar for these 16, then try the lanes again
                int end = i + 16;
                for (; i < end; i++)
                {
                    Unsafe.Add(ref dst, i) = buffer.ReadInt32();
                }
            }
        }
        for (; i < count; i++)
        {
            Unsafe.Add(ref dst, i) = buffer.ReadInt32();
        }
    }
}
