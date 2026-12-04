extern alias V3;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Principal;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;

if (args.Contains("--verify"))
{
    var ok = VerifySum();
    ok &= VerifyTryWriteInt32();
    ok &= VerifyTryReadInt32();
    ok &= VerifyUtf8Transcode();
    ok &= VerifyNarrowWrite();
    ok &= VerifyExtTimestampWrite();
    ok &= VerifyPocoSerializers();
    ok &= VerifyNbOfficial();
    ok &= VerifyAnswer();
    ok &= VerifyAnswerMap();
    ok &= VerifyReflectionObject();
    ok &= VerifyAnswerBufferTier();
    ok &= VerifyGetRefVsGetSpan();
    ok &= VerifyLinkedListWalk();
    ok &= VerifyStackPool();
    ok &= VerifyDictSlotWrite();
    ok &= VerifySipHash();
    ok &= VerifyDictComparer();
    ok &= VerifyPriorityQueueBuild();
    ok &= VerifyFloatWeave();
    ok &= VerifyBoolSByteWidth();
    ok &= VerifyLadderSuperlane();
    ok &= VerifyInt32WideWeave();
    ok &= VerifyLadderWideWeave();
    ok &= VerifyMapKeyMatch();
    ok &= VerifyMapKeyCompareFold();
    ok &= VerifyMapKeyEmitShape();
    ok &= VerifyArrayDeserializeShape();
    ok &= VerifyCursorReadProbe();
    ok &= VerifyConstructionMapDeserialize();
    ok &= VerifyElementGuardHoist();
    ok &= VerifyFixedHeaderFuse();
    ok &= VerifyFloatRunFuse();
    ok &= VerifyNullableRead();
    ok &= VerifyEnumArray();
    ok &= VerifyInt32MidLane();
    ok &= VerifyObjectNilFirst();
    Console.WriteLine(ok ? "all OK" : "FAILED");
    return ok ? 0 : 1;
}

// runs every RedoxBenchmark dataset's Setup gate in-process (byte identity across the msgpack
// libraries + roundtrip of every row) and prints the wire sizes; seconds instead of a BDN pilot
if (args.Contains("--redox-check"))
{
    var ok = RedoxCheck.RunAll();
    Console.WriteLine(ok ? "all OK" : "FAILED");
    return ok ? 0 : 1;
}

// opt-in: allocates multi-GB strings/buffers to reach the > 715,827,880-char huge-string
// paths of GetMaxStringByteCount / WriteString, which --verify cannot exercise
if (args.Contains("--verify-huge"))
{
    var ok = VerifyHugeString();
    Console.WriteLine(ok ? "all OK" : "FAILED");
    return ok ? 0 : 1;
}

// runs AnswerPipeBenchmark's Setup once in-process: every row executes under a timeout with
// the pipe-empty and roundtrip checks, so a library that reads to end-of-stream or never
// flushes is caught in seconds instead of after a full BenchmarkDotNet pilot stage
if (args.Contains("--answer-pipe-check"))
{
    new AnswerPipeBenchmark().Setup();
    Console.WriteLine("AnswerPipeBenchmark setup: every row completed, consumed exactly its message, and roundtripped");
    return 0;
}

// runs SimdjsonTwitterBenchmark's Setup once in-process: every serialize row reads back and every
// partial read of the whole document yields simdjson's structs; prints the sizes
if (args.Contains("--simdjson-check"))
{
    var simdjson = new SimdjsonTwitterBenchmark();
    simdjson.Setup();
    Console.WriteLine($"the structs:        v4 array {simdjson.V4Length:N0} | v4 map {simdjson.V4MapLength:N0} | nb array {simdjson.NerdbankLength:N0} | nb map {simdjson.NerdbankMapLength:N0} | json {simdjson.JsonLength:N0}   (bytes written)");
    Console.WriteLine($"the whole document: v4 array {simdjson.WholeV4Length:N0} | v4 map {simdjson.WholeV4MapLength:N0} | twitter.json {simdjson.WholeFileLength:N0}   (bytes read)");
    Console.WriteLine("SimdjsonTwitterBenchmark setup: all OK");
    return 0;
}

// runs BoundaryScannerBenchmark's Setup once in-process: every candidate scanner against the
// shipped one on whole / split-at-every-offset / grown-byte-by-byte inputs
if (args.Contains("--scanner-check"))
{
    new BoundaryScannerBenchmark().Setup();
    Console.WriteLine("BoundaryScannerBenchmark setup: every candidate agrees with the shipped scanner");
    return 0;
}

// prints the wire size of each serializer's AnswerBenchmark payload (for reports)
if (args.Contains("--answer-sizes"))
{
    var b = new AnswerBenchmark();
    b.Setup();
    Console.WriteLine($"msgpack array (V4 == MessagePack-CSharp): {b.SerializeV4().Length} B");
    Console.WriteLine($"msgpack array (V4 DotNetOptimized):       {b.SerializeV4DotNetOptimized().Length} B");
    Console.WriteLine($"msgpack array (Nerdbank):                 {b.SerializeNerdbank().Length} B");
    Console.WriteLine($"msgpack array (ShapeShift.MsgPack):       {b.SerializeShapeShiftMsgPackArray().Length} B");
    Console.WriteLine($"protobuf (protobuf-net):                  {b.SerializeProtobufNet().Length} B");
    Console.WriteLine($"Orleans (Microsoft.Orleans):              {b.SerializeOrleans().Length} B");
    Console.WriteLine($"protobuf (Google.Protobuf):               {b.SerializeGoogleProtobuf().Length} B");
    Console.WriteLine($"JSON (System.Text.Json):                  {b.SerializeSystemTextJson().Length} B");
    Console.WriteLine($"JSON (Newtonsoft.Json):                   {b.SerializeNewtonsoftJson().Length} B");
    Console.WriteLine($"JSON (ShapeShift.Json):                   {b.SerializeShapeShiftJson().Length} B");
    Console.WriteLine($"protobuf-style (ShapeShift.Protobuf):     {b.SerializeShapeShiftProtobuf().Length} B");
    Console.WriteLine($"BCS (BcsSharp):                           {b.SerializeBcsSharp().Length} B");
    var m = new AnswerMapBenchmark();
    m.Setup();
    Console.WriteLine($"msgpack map (V4 == MessagePack-CSharp):   {m.SerializeV4().Length} B");
    Console.WriteLine($"msgpack map (Nerdbank):                   {m.SerializeNerdbank().Length} B");
    Console.WriteLine($"msgpack map (ShapeShift.MsgPack):         {m.SerializeShapeShiftMsgPackMap().Length} B");
    Console.WriteLine($"msgpack map (RE:Dox):                     {m.SerializeREDoxMsgPackMap().Length} B");
    // fairness guard: the source graph must not share instances — Orleans' wire protocol
    // writes duplicate references as back-references (verified: rehydrates as shared
    // instances too), which would shrink its wire/allocations against copy-semantics
    // formats on data the others never get to dedupe
    var src = AnswerBenchmark.CreateAnswer();
    if (ReferenceEquals(src.last_editor, src.comments![1].owner)
        || ReferenceEquals(src.comments[0].owner, src.comments[2].owner))
    {
        Console.WriteLine("WARNING: CreateAnswer() shares instances — reference-tracking serializers would be measured on different logical data");
    }
    return 0;
}

// hot-loops the V4 candidates of NerdbankOfficialBenchmark so DOTNET_JitDisasm can capture
// their Tier1 code — BDN's DisassemblyDiagnoser silently produces no output for these methods
// (only the Nerdbank ones get disassembled). Usage:
//   $env:DOTNET_JitDisasm = "*_V4 *NbPoco*Formatter*"; dotnet run -c Release -- --jit-nb
// hot-loops the SipHashBenchmark candidates for DOTNET_JitDisasm capture (BDN's diagnoser
// produced an empty asm.md for this class). Usage:
//   $env:DOTNET_JitDisasm = "*SipHash*:*"; dotnet run -c Release -- --jit-siphash
if (args.Contains("--jit-siphash"))
{
    var b = new SipHashBenchmark { N = 32 };
    b.Setup();
    var sink = 0;
    for (int i = 0; i < 30_000_000; i++)
    {
        sink += b.Reference_1to1();
        sink += b.BlockRead();
        sink += b.BlockReadUnrolled();
    }
    return sink == 0 ? 0 : 0;
}

if (args.Contains("--jit-nb"))
{
    var b = new NerdbankOfficialBenchmark();
    b.Setup();
    // ~30M calls x ~100ns keeps the process alive long enough for tier1 promotion + rejit
    for (int i = 0; i < 30_000_000; i++)
    {
        b.SerializeAsArray_V4();
        b.DeserializeAsArray_V4();
        b.SerializeMap_V4();
        b.DeserializeMap_V4();
    }
    return 0;
}

// hot-loops the bare-int entry benchmark for DOTNET_JitDisasm capture (V4 entries are
// NA under BDN's diagnoser: EH + byref ref-struct local). The entry chain has try/finally,
// so it never inlines into Main's OSR compile and gets its own Tier1 body. Usage:
//   $env:DOTNET_JitDisasm = "*MessagePackSerializer:Deserialize* *DeserializeSpanCore* *DeserializeV4* *SerializeV4*"; dotnet run -c Release -- --jit-int32
if (args.Contains("--jit-int32"))
{
    var b = new Int32ValueBenchmark { Value = 3000 };
    b.Setup();
    var sink = 0;
    for (int i = 0; i < 30_000_000; i++)
    {
        sink += b.DeserializeV4();
        sink += b.SerializeV4().Length;
    }
    return sink == 0 ? 0 : 0;
}

// hot-loops bare-string deserialization for DOTNET_JitDisasm capture (the string
// counterpart of --jit-int32: T=string rides the shared __Canon entry until inlining
// re-specializes it). Usage:
//   $env:DOTNET_JitDisasm = "*<Main>* *StringFormatter*:* *ReadString* *MessagePackSerializer:Deserialize*"; dotnet run -c Release -- --jit-string
if (args.Contains("--jit-string"))
{
    var payload = MessagePack.MessagePackSerializer.Serialize("The quick brown fox");
    var sink = 0;
    for (int i = 0; i < 100_000_000; i++)
    {
        sink += MessagePack.MessagePackSerializer.Deserialize<string>(payload)!.Length;
    }
    return sink == 0 ? 0 : 0;
}

// the Nerdbank twin of --jit-int32, kept as a separate process so each library's PGO
// profile stays clean. Usage:
//   $env:DOTNET_JitDisasm = "*Nerdbank* *DeserializeNerdbank*"; dotnet run -c Release -- --jit-int32-nb
if (args.Contains("--jit-int32-nb"))
{
    var b = new Int32ValueBenchmark { Value = 3000 };
    b.Setup();
    var sink = 0;
    for (int i = 0; i < 100_000_000; i++)
    {
        sink += b.DeserializeNerdbank();
    }
    return sink == 0 ? 0 : 0;
}

// deserialize-only three-way entry comparison (v4 / v3 / Nerdbank), one process per library so
// each PGO profile stays clean. The call goes through a NoInlining wrapper so the wrapper tiers
// up by call count with full dynamic PGO — the shape BDN measures — instead of riding Main's
// OSR compile, whose inline budget is exhausted by the size of this file's top-level Main. Usage:
//   $env:DOTNET_JitDisasm = "*JitInt32*"; dotnet run -c Release -- --jit-int32-de=v4   (or v3 / nb)
if (args.FirstOrDefault(a => a.StartsWith("--jit-int32-de=")) is { } jitInt32De)
{
    var b = new Int32ValueBenchmark { Value = 3000 };
    b.Setup();
    var sink = 0;
    switch (jitInt32De.Substring("--jit-int32-de=".Length))
    {
        case "v4": for (int i = 0; i < 200_000_000; i++) sink += JitInt32V4(b); break;
        case "v3": for (int i = 0; i < 200_000_000; i++) sink += JitInt32V3(b); break;
        case "nb": for (int i = 0; i < 200_000_000; i++) sink += JitInt32Nb(b); break;
        default: throw new ArgumentException(jitInt32De);
    }
    return sink == 0 ? 0 : 0;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int JitInt32V4(Int32ValueBenchmark b) => b.DeserializeV4();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int JitInt32V3(Int32ValueBenchmark b) => b.DeserializeMpcs();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int JitInt32Nb(Int32ValueBenchmark b) => b.DeserializeNerdbank();
}

// hot-loops AnswerBenchmark.DeserializeV4 for a fixed wall time so a sampling profiler has one steady workload to
// look at (BDN's own process spends most of its time outside the measured call). The NoInlining wrapper is the frame
// to filter stacks on. No tool needed for the capture, the runtime writes the trace itself. Usage:
//   $env:DOTNET_EnableEventPipe = "1"; $env:DOTNET_EventPipeOutputPath = "answer-de.nettrace"
//   dotnet run -c Release -- --profile-answer-de=20      (seconds)
// The .nettrace opens in PerfView or Visual Studio. Read it as a method-level view only: the sample profiler walks
// managed frames at suspension points, so allocation helpers and inlined reads are charged to the caller, and short
// leaf calls are under-counted. AnswerDeserializeBreakdownBenchmark splits what this cannot.
if (args.FirstOrDefault(a => a.StartsWith("--profile-answer-de=")) is { } profileAnswerDe)
{
    var seconds = int.Parse(profileAnswerDe.Substring("--profile-answer-de=".Length));
    var b = new AnswerBenchmark();
    b.Setup();
    for (int i = 0; i < 200_000; i++) ProfileAnswerDeserialize(b); // tier up before the clock starts
    var watch = System.Diagnostics.Stopwatch.StartNew();
    long iterations = 0;
    while (watch.Elapsed.TotalSeconds < seconds)
    {
        for (int i = 0; i < 10_000; i++) ProfileAnswerDeserialize(b);
        iterations += 10_000;
    }
    Console.WriteLine($"{iterations} iterations, {watch.Elapsed.TotalMilliseconds * 1_000_000 / iterations:F1} ns/op");
    return 0;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static Answer ProfileAnswerDeserialize(AnswerBenchmark b) => b.DeserializeV4();
}

// same NoInlining-wrapper hot-loop for one AlternatingTypeBenchmark row, picked by method name. Usage:
//   $env:DOTNET_JitDisasm = "*JitAlt* AlternatingTypeBenchmark:*"; dotnet run -c Release -- --jit-alt=IntBoolV4
if (args.FirstOrDefault(a => a.StartsWith("--jit-alt=")) is { } jitAlt)
{
    var b = new AlternatingTypeBenchmark();
    b.Setup();
    var f = typeof(AlternatingTypeBenchmark).GetMethod(jitAlt.Substring("--jit-alt=".Length))!.CreateDelegate<Func<int>>(b);
    var sink = 0;
    for (int i = 0; i < 100_000_000; i++) sink += JitAltInvoke(f);
    return sink == 0 ? 0 : 0;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int JitAltInvoke(Func<int> f) => f();
}

// hot-loops the non-generic Deserialize over four types per iteration, so the call site is megamorphic and every
// NonGenericEntry<T>.Deserialize gets its own Tier1 body: checks that the shared-box branches (bool / Nil) fold
// per instantiation and leave the int and reference-type bodies untouched. Usage:
//   $env:DOTNET_JitDisasm = "*NonGenericEntry*:Deserialize*"; dotnet run -c Release -- --jit-ngbox
if (args.Contains("--jit-ngbox"))
{
    var boolBytes = MessagePack.MessagePackSerializer.Serialize(true);
    var intBytes = MessagePack.MessagePackSerializer.Serialize(8);
    var stringBytes = MessagePack.MessagePackSerializer.Serialize("abc");
    var nilBytes = MessagePack.MessagePackSerializer.Serialize(MessagePack.Nil.Default);
    var sink = 0;
    for (int i = 0; i < 50_000_000; i++)
    {
        sink += MessagePack.MessagePackSerializer.Deserialize(typeof(bool), boolBytes)!.GetHashCode();
        sink += MessagePack.MessagePackSerializer.Deserialize(typeof(int), intBytes)!.GetHashCode();
        sink += MessagePack.MessagePackSerializer.Deserialize(typeof(string), stringBytes)!.GetHashCode();
        sink += MessagePack.MessagePackSerializer.Deserialize(typeof(MessagePack.Nil), nilBytes)!.GetHashCode();
    }
    return sink == 0 ? 0 : 0;
}

// runs AsyncPipeBenchmark's GlobalSetup sanity checks (every competitor must see every
// message) without BDN — the async paths are outside --verify. Usage:
//   dotnet run -c Release -- --asyncpipe-sanity
if (args.Contains("--asyncpipe-sanity"))
{
    try
    {
        new AsyncPipeBenchmark().Setup();
        Console.WriteLine("all OK");
        return 0;
    }
    catch (Exception exception)
    {
        Console.WriteLine(exception.Message);
        return 1;
    }
}

// same JitDisasm hot-loop for the async pass-1 boundary scanner (token-dense payload:
// array16 of 1000 fixints — verifies TryReadToken's fixint fast path inlines into the
// scan loop and only TryReadTokenSlow remains as a cold call). Usage:
//   $env:DOTNET_JitDisasm = "*TryFindEnd* *ScanTokens*"; dotnet run -c Release -- --jit-tokenscan
if (args.Contains("--jit-tokenscan"))
{
    var payload = new byte[3 + 1000];
    payload[0] = 0xdc; payload[1] = 0x03; payload[2] = 0xe8; // array16(1000)
    for (int i = 0; i < 1000; i++) payload[3 + i] = (byte)(i & 0x7f); // positive fixints
    var sequence = new System.Buffers.ReadOnlySequence<byte>(payload);
    long sink = 0;
    for (int i = 0; i < 1_000_000; i++)
    {
        var scanner = new MessagePack.MessagePackBoundaryScanner();
        scanner.TryFindEnd(sequence);
        sink += scanner.Consumed;
    }
    return sink == 0 ? 0 : 0;
}

// hot-loops the EntryTryFinallyCostBenchmark entry-shape variants for DOTNET_JitDisasm capture — the
// try/finally ones are silently dropped by DisassemblyDiagnoser (round 2 finding). Usage:
//   $env:DOTNET_JitDisasm = "*EntryShapeProbe*"; dotnet run -c Release -- --jit-entryshape
if (args.Contains("--jit-entryshape"))
{
    var b = new EntryTryFinallyCostBenchmark();
    b.Setup();
    for (int i = 0; i < 3_000_000; i++)
    {
        b.PocoTryFinally();
        b.PocoNoTryFinally();
        b.PocoNoDispose();
    }
    return 0;
}

// same JitDisasm hot-loop for the FormatterResolutionBenchmark entry variants
if (args.Contains("--jit-resolution"))
{
    var b = new FormatterResolutionBenchmark();
    b.Setup();
    for (int i = 0; i < 3_000_000; i++)
    {
        b.DefaultSerialize();
        b.CustomSerialize();
        b.NewSerializerEachCall();
    }
    return 0;
}

// same JitDisasm hot-loop for the WriteBufferBatchBenchmark buffer/formatter variants
if (args.Contains("--jit-writebuffer"))
{
    var b = new WriteBufferBatchBenchmark();
    b.Setup();
    for (int i = 0; i < 3_000_000; i++)
    {
        b.Current();
        b.BatchFormatter();
    }
    return 0;
}

// same JitDisasm hot-loop for the PocoPerValueVsBatchBenchmark per-value/batch formatter shapes
if (args.Contains("--jit-pocoshape"))
{
    var b = new PocoPerValueVsBatchBenchmark();
    b.Setup();
    for (int i = 0; i < 3_000_000; i++)
    {
        b.SerializePerValue();
        b.SerializeBatch();
        b.DeserializePerValue();
        b.DeserializeBatch();
    }
    return 0;
}

// same JitDisasm hot-loop for the MapKeyEmitShapeBenchmark key-match skeleton variants.
// One variant per process (--jit-mapshape-chain / --jit-mapshape-automata / --jit-mapshape
// for all four): PGO's guarded devirtualization of the formatter interface call inside the
// shared Deserialize<NbPocoMap> entry is monomorphic under BDN (one process per benchmark)
// but polymorphic if all variants share a process, so entry-chain captures must isolate. Usage:
//   $env:DOTNET_JitDisasm = "*Deserialize*"; dotnet run -c Release -- --jit-mapshape-automata
if (args.Contains("--jit-mapshape") || args.Contains("--jit-mapshape-chain") || args.Contains("--jit-mapshape-automata"))
{
    var b = new MapKeyEmitShapeBenchmark();
    b.Setup();
    var all = args.Contains("--jit-mapshape");
    var chain = args.Contains("--jit-mapshape-chain");
    for (int i = 0; i < 3_000_000; i++)
    {
        if (all || chain)
        {
            b.DeserializeChainShape();
        }
        if (all || !chain)
        {
            b.DeserializeAutomataShape();
        }
        if (all)
        {
            b.DeserializeChainContinue();
            b.DeserializeAutomataNoSwitch();
        }
    }
    return 0;
}

// same JitDisasm hot-loop for the NestedFormatterDispatchBenchmark nested-dispatch variants
if (args.Contains("--jit-nesteddispatch"))
{
    var b = new NestedFormatterDispatchBenchmark();
    b.Setup();
    for (int i = 0; i < 3_000_000; i++)
    {
        b.SerializeIfaceField();
        b.SerializePerCall();
        b.SerializeDirect();
        b.SerializeFlat();
        b.DeserializeIfaceField();
        b.DeserializePerCall();
        b.DeserializeDirect();
        b.DeserializeFlat();
    }
    return 0;
}

// --jitdisasm=<pattern> plants DOTNET_JitDisasm into the BDN CHILD process via the job
// (plain env vars never propagate to BDN children); the disasm lands in the child's
// console output, which BDN copies into BenchmarkDotNet.Artifacts/*.log
var jitDisasmArg = args.FirstOrDefault(static a => a.StartsWith("--jitdisasm=", StringComparison.Ordinal));
var job = Job.ShortRun; // 3 warmup + 3 iterations, fast feedback loop for AI iteration
if (jitDisasmArg is not null)
{
    args = args.Where(static a => !a.StartsWith("--jitdisasm=", StringComparison.Ordinal)).ToArray();
    job = job.WithEnvironmentVariable("DOTNET_JitDisasm", jitDisasmArg.Substring("--jitdisasm=".Length));
}
// --iterations=N widens ShortRun's 3 measured iterations (whole-document rows such as RedoxBenchmark
// run milliseconds per op, where 3 iterations leave a wide error bar)
if (args.FirstOrDefault(static a => a.StartsWith("--iterations=", StringComparison.Ordinal)) is { } iterationsArg)
{
    args = args.Where(static a => !a.StartsWith("--iterations=", StringComparison.Ordinal)).ToArray();
    job = job.WithIterationCount(int.Parse(iterationsArg.Substring("--iterations=".Length)));
}
// --no-disasm drops the DisassemblyDiagnoser (an extra process per row; pointless for the
// whole-document rows and for anything whose asm is not the question)
var noDisasm = args.Contains("--no-disasm");
args = args.Where(static a => a != "--no-disasm").ToArray();
var config = ManualConfig.Create(DefaultConfig.Instance)
    .AddJob(job)
    .AddDiagnoser(MemoryDiagnoser.Default)
    .AddExporter(JsonExporter.Full);
if (!noDisasm)
{
    config.AddDiagnoser(new DisassemblyDiagnoser(new DisassemblyDiagnoserConfig(
        maxDepth: 3,
        printSource: true,
        exportGithubMarkdown: true,
        exportCombinedDisassemblyReport: true)));
}

// ETW kernel session requires elevation; enable counters only when elevated so
// non-admin runs still work (without the counter columns)
var isElevated = OperatingSystem.IsWindows()
    && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
if (isElevated)
{
    config.AddHardwareCounters(
        HardwareCounter.BranchMispredictions,
        HardwareCounter.BranchInstructions,
        HardwareCounter.InstructionRetired, // with TotalCycles gives IPC: low IPC = latency-bound (dependency chain)
        HardwareCounter.TotalCycles);
}
else
{
    Console.WriteLine("// not elevated: HardwareCounters disabled (run elevated to collect counters)");
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
return 0;

// the three serializers in SerializerPocoBenchmark must produce byte-identical payloads
// (all use the array-of-3 format) and deserialize each other's output before comparing speed
static bool VerifyPocoSerializers()
{
    var ok = true;
    var b = new SerializerPocoBenchmark();
    b.Setup();

    var csharp = b.SerializeMessagePackCSharp();
    var payloads = new Dictionary<string, byte[]>
    {
        [nameof(b.SerializeV4)] = b.SerializeV4(),
        [nameof(b.SerializeNerdbank)] = b.SerializeNerdbank(),
    };
    foreach (var (name, actual) in payloads)
    {
        if (!actual.AsSpan().SequenceEqual(csharp))
        {
            ok = false;
            Console.WriteLine($"NG Poco {name}: [{Convert.ToHexString(actual)}] expected [{Convert.ToHexString(csharp)}]");
        }
    }

    var expected = b.DeserializeMessagePackCSharp();
    var people = new Dictionary<string, BenchPerson>
    {
        [nameof(b.DeserializeV4)] = b.DeserializeV4(),
        [nameof(b.DeserializeNerdbank)] = b.DeserializeNerdbank(),
    };
    foreach (var (name, actual) in people)
    {
        if (actual.Id != expected.Id || actual.Name != expected.Name || actual.Score != expected.Score)
        {
            ok = false;
            Console.WriteLine($"NG Poco {name}: ({actual.Id}, {actual.Name}, {actual.Score}) expected ({expected.Id}, {expected.Name}, {expected.Score})");
        }
    }
    return ok;
}

// MessagePack in NerdbankOfficialBenchmark must produce byte-identical payloads to the
// MessagePack-CSharp baseline for both POCO shapes (map with string keys / array), on both
// serialize entry points the benchmark exercises (byte[] and reused IBufferWriter). The
// deserialize side reads a ReadOnlySequence: verified contiguous AND split at every byte
// position into two segments, which exercises ReadOnlySequenceReadBuffer's stitched-window
// slow paths (a key or value straddling a segment boundary).
// AnswerBenchmark.Setup() is self-verifying: it demands V4 bytes == MessagePack-CSharp
// oracle bytes on the nested Stack Overflow Answer graph and re-serializes every library's
// roundtripped object through the oracle for byte-identity. It throws on any mismatch.
// SipHashBenchmark candidates must match the Internal/SipHash.cs 1:1 reference port
// bit-for-bit on lengths 0..129 (every tail residue across zero/one/many whole blocks)
static bool VerifySipHash()
{
    try
    {
        SipHashBenchmark.VerifyCandidates();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG SipHash: {ex.Message}");
        return false;
    }
}

// every emit-shape formatter variant must roundtrip the NbPocoMap payload identically (Setup is self-verifying)
static bool VerifyMapKeyEmitShape()
{
    try
    {
        new MapKeyEmitShapeBenchmark().Setup();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG MapKeyEmitShape: {ex.Message}");
        return false;
    }
}

// every array-loop shape candidate must read fields [0, min(count, N)), preserve untouched
// members, and fully consume the payload on a count sweep 0..N+8, and match the LoopSwitch
// oracle checksum on every generated distribution
static bool VerifyArrayDeserializeShape()
{
    try
    {
        ArrayDeserializeShape16Benchmark.VerifyCandidates();
        ArrayDeserializeShape4Benchmark.VerifyCandidates();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG ArrayDeserializeShape: {ex.Message}");
        return false;
    }
}

// construction-type roundtrip + populate identity/skip semantics (Setup is self-verifying)
static bool VerifyConstructionMapDeserialize()
{
    try
    {
        new ConstructionMapDeserializeBenchmark().Setup();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG ConstructionMapDeserialize: {ex.Message}");
        return false;
    }
}

// the cursor probe candidates must produce the buffer-read oracle sum (Setup is self-verifying)
static bool VerifyCursorReadProbe()
{
    try
    {
        new CursorReadProbeBenchmark().Setup();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG CursorReadProbe: {ex.Message}");
        return false;
    }
}

// every guard-hoisted serialize shape must be byte-identical to the checked public-API oracle
// at chunk and header boundary element counts on both width distributions
static bool VerifyElementGuardHoist()
{
    try
    {
        ElementGuardHoistBenchmark.VerifyCandidates();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG ElementGuardHoist: {ex.Message}");
        return false;
    }
}

// every fused-header read shape must decode arity 0..6 and array16-coded payloads with
// correct fields, stale-sentinel preservation, and full consumption
static bool VerifyFixedHeaderFuse()
{
    try
    {
        FixedHeaderFuseBenchmark.VerifyCandidates();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG FixedHeaderFuse: {ex.Message}");
        return false;
    }
}

// the fused float-run read shapes must match the shipped loop on arity 0..N+3, on members coded as float64 / int,
// and on every truncation (same fields, same consumption, same exception)
static bool VerifyObjectNilFirst()
{
    try
    {
        ObjectNilFirstBenchmark.VerifyCandidates();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG ObjectNilFirst: {ex.Message}");
        return false;
    }
}

static bool VerifyInt32MidLane()
{
    try
    {
        Int32MidLaneBenchmark.VerifyCandidates();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG Int32MidLane: {ex.Message}");
        return false;
    }
}

static bool VerifyFloatRunFuse()
{
    try
    {
        FloatRunFuseBenchmark.VerifyCandidates();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG FloatRunFuse: {ex.Message}");
        return false;
    }
}

// the one-window nullable int / bool readers must agree with `TryReadNil() ? null : Read()` on every first byte,
// payload pattern and truncation (same value, same consumption, same exception), and the Answer twins built on
// them must roundtrip the Answer payload
static bool VerifyNullableRead()
{
    try
    {
        NullableReadBenchmark.VerifyCandidates();
        new AnswerNullableReadEndToEndBenchmark().Setup();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG NullableRead: {ex.Message}");
        return false;
    }
}

// the map-key matcher candidates must agree with the linear SequenceEqual oracle on every generated distribution and on adversarial keys (NUL paddings, truncations, mutations, extensions), and the hint matcher must hit only its own slot
static bool VerifyMapKeyMatch()
{
    try
    {
        MapKeyMatchBenchmark.VerifyCandidates();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG MapKeyMatch: {ex.Message}");
        return false;
    }
}

// the && chain and XOR-OR fold matchers must agree with the string oracle on adversarial keys (truncations, NUL
// paddings, every single-byte flip, extensions) for both key sets, and on every generated distribution
static bool VerifyMapKeyCompareFold()
{
    try
    {
        MapKeyCompareFoldBenchmark.VerifyCandidates();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG MapKeyCompareFold: {ex.Message}");
        return false;
    }
}

// the fixed-4-byte comparer specialization must fold to exactly SipHash.Hash64 of the
// value's LE bytes under the same key
static bool VerifyDictComparer()
{
    try
    {
        DictionaryComparerInt32Benchmark.VerifyCandidates();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG DictComparer: {ex.Message}");
        return false;
    }
}

// the three PriorityQueue build shapes must drain to the same (priority, element) multiset
static bool VerifyPriorityQueueBuild()
{
    try
    {
        PriorityQueueBuildBenchmark.VerifyCandidates();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG PriorityQueueBuild: {ex.Message}");
        return false;
    }
}

// every weave candidate (serialize tiers 512/256/128, decode gathers) must be
// bit-identical to the scalar reference on random full-range bit patterns (NaN payloads
// and subnormals included), at sizes around every tier's iteration boundary, and the
// decoders must reject a corrupted code byte
static bool VerifyFloatWeave()
{
    var ok = true;
    var rand = new Random(42);
    foreach (var n in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 12, 13, 14, 15, 16, 17, 20, 21, 26, 27, 28, 29, 30, 64, 100, 1000 })
    {
        var floats = new float[n];
        var doubles = new double[n];
        for (int i = 0; i < n; i++)
        {
            floats[i] = BitConverter.Int32BitsToSingle(rand.Next(int.MinValue, int.MaxValue));
            doubles[i] = BitConverter.Int64BitsToDouble(rand.NextInt64(long.MinValue, long.MaxValue));
        }
        ok &= FloatWeaveVerify.VerifyAll(floats, doubles);
    }
    return ok;
}

// the bool/sbyte width-cascade candidates must match the scalar reference at sizes
// around every cascade boundary (64/32/16 remainders)
static bool VerifyBoolSByteWidth()
{
    var ok = true;
    var rand = new Random(42);
    foreach (var n in new[] { 0, 1, 15, 16, 17, 31, 32, 33, 47, 48, 63, 64, 65, 95, 96, 97, 127, 128, 129, 1000 })
    {
        var bools = new bool[n];
        var sbytes = new sbyte[n];
        for (int i = 0; i < n; i++)
        {
            bools[i] = rand.Next(2) == 0;
            sbytes[i] = (sbyte)rand.Next(-32, 128);
        }
        ok &= BoolSByteWidthVerify.VerifyAll(bools, sbytes);
    }
    return ok;
}

// the enum array codec pun (EnumArrayFormatter) must match v3 and the per-element control
// byte for byte at sizes around the 16/32/64-lane boundaries, on both distributions
static bool VerifyEnumArray()
{
    var ok = true;
    var perElement = new MessagePack.MessagePackSerializerOptions(new MessagePack.MessagePackFormatterResolver(
        [new PerElementEnumArrayFactory(), MessagePack.BuiltInFormatterFactory.Instance, MessagePack.GenericFormatterFactory.Instance]));
    foreach (var dist in new[] { "Small", "Mixed" })
    {
        foreach (var n in new[] { 0, 1, 15, 16, 17, 31, 32, 33, 63, 64, 65, 100, 1000 })
        {
            var bench = new EnumArrayFormatterBenchmark { N = n, Dist = dist };
            try
            {
                bench.Setup(); // Setup verifies every candidate and throws on the first disagreement
            }
            catch (InvalidOperationException e)
            {
                Console.WriteLine($"EnumArray {dist} n={n}: {e.Message}");
                ok = false;
            }
        }
    }
    return ok;
}

// the short/long superlane candidates must match the scalar reference on every
// distribution at sizes around the 16-token (short) and 8-token (long) boundaries,
// and the decode gates must reject out-of-range unsigned wide tokens
static bool VerifyLadderSuperlane()
{
    var ok = true;
    foreach (var dist in new[] { "fixint", "wide", "mixed" })
    {
        foreach (var n in new[] { 0, 1, 7, 8, 9, 15, 16, 17, 23, 24, 31, 32, 33, 100, 1000 })
        {
            var (shorts, longs) = LadderSuperlaneBenchmark.MakeData(n, dist, 42 + n);
            ok &= LadderSuperlaneVerify.VerifyAll(shorts, longs);
        }
    }
    return ok;
}

// the int32 wide-weave candidates must match the constant-stride scalar reference at
// sizes around the 16-block and 6/3-token window boundaries, on random-sign all-wide
// data including int.MinValue/MaxValue, and the decode gates must reject corrupted
// codes and out-of-int-range uint32 tokens
static bool VerifyInt32WideWeave()
{
    var ok = true;
    var rand = new Random(42);
    foreach (var n in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 12, 15, 16, 17, 18, 21, 22, 23, 24, 31, 32, 33, 47, 48, 64, 100, 1000 })
    {
        var data = new int[n];
        for (int i = 0; i < n; i++)
        {
            int magnitude = rand.Next(65537, int.MaxValue);
            data[i] = rand.Next(2) == 0 ? magnitude : -magnitude;
        }
        if (n >= 2)
        {
            data[0] = int.MaxValue;
            data[n - 1] = int.MinValue;
        }
        ok &= Int32WideWeaveVerify.VerifyAll(data);
    }
    return ok;
}

// the short/long wide-weave candidates must match the constant-stride scalar reference
// at sizes around the 16/8-block and 10/7/5/3/1-token window boundaries, on random-sign
// all-wide data including the type extremes, and the decode gates must reject corrupted
// codes and out-of-range unsigned wide tokens
static bool VerifyLadderWideWeave()
{
    var ok = true;
    foreach (var n in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 14, 15, 16, 17, 18, 21, 23, 24, 31, 32, 33, 47, 48, 64, 100, 1000 })
    {
        var (shorts, longs) = LadderWideWeaveBenchmark.MakeWideData(n, 42 + n);
        ok &= LadderWideWeaveVerify.VerifyAll(shorts, longs);
    }
    return ok;
}

static bool VerifyAnswer()
{
    try
    {
        new AnswerBenchmark().Setup();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG Answer: {ex.Message}");
        return false;
    }
}

// AnswerMapBenchmark.Setup() is self-verifying: STJ bridge integrity, v4 map bytes ==
// v3 oracle, source-gen twin roundtrip, per-serializer map roundtrips
static bool VerifyAnswerMap()
{
    try
    {
        new AnswerMapBenchmark().Setup();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG AnswerMap: {ex.Message}");
        return false;
    }
}

// ReflectionObjectBenchmark.Setup() is self-verifying: generated, reflection and v3-emit
// bytes must be identical and both non-generated paths must roundtrip
static bool VerifyReflectionObject()
{
    try
    {
        new ReflectionObjectBenchmark().Setup();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG ReflectionObject: {ex.Message}");
        return false;
    }
}

// AnswerBufferTierBenchmark.Setup() is self-verifying: DirectFast/DirectCompatible
// serialize bytes must equal the endpoint bytes, both direct deserialize paths roundtrip
static bool VerifyAnswerBufferTier()
{
    try
    {
        new AnswerBufferTierBenchmark().Setup();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG AnswerBufferTier: {ex.Message}");
        return false;
    }
}

// GetReferenceVsGetSpanBenchmark.Setup() is self-verifying: all four write paths
// (2 buffers x 2 access styles) must be byte-identical to the MessagePack-CSharp oracle
static bool VerifyGetRefVsGetSpan()
{
    try
    {
        new GetReferenceVsGetSpanBenchmark().Setup();
        return true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"NG GetRefVsGetSpan: {ex.Message}");
        return false;
    }
}

static bool VerifyNbOfficial()
{
    var ok = true;
    var b = new NerdbankOfficialBenchmark();
    b.Setup(); // registers the V4 formatters

    var cases = new (string Name, byte[] Expected, Func<byte[]> SerializeV4, Action<ArrayBufferWriter<byte>> SerializeV4Writer, Func<ReadOnlySequence<byte>, (int Int, string? Str)> DeserializeV4)[]
    {
        ("map",
            V3::MessagePack.MessagePackSerializer.Serialize(NbData.PocoMapSingle, V3::MessagePack.MessagePackSerializerOptions.Standard),
            () => MessagePack.MessagePackSerializer.Serialize(NbData.PocoMapSingle),
            w => MessagePack.MessagePackSerializer.Serialize(w, NbData.PocoMapSingle),
            seq => { var v = MessagePack.MessagePackSerializer.Deserialize<NbPocoMap>(seq); return (v.SomeInt, v.SomeString); }),
        ("array",
            V3::MessagePack.MessagePackSerializer.Serialize(NbData.PocoAsArraySingle, V3::MessagePack.MessagePackSerializerOptions.Standard),
            () => MessagePack.MessagePackSerializer.Serialize(NbData.PocoAsArraySingle),
            w => MessagePack.MessagePackSerializer.Serialize(w, NbData.PocoAsArraySingle),
            seq => { var v = MessagePack.MessagePackSerializer.Deserialize<NbPocoAsArray>(seq); return (v.SomeInt, v.SomeString); }),
    };

    foreach (var (name, expected, serialize, serializeWriter, deserialize) in cases)
    {
        var actual = serialize();
        if (!actual.AsSpan().SequenceEqual(expected))
        {
            ok = false;
            Console.WriteLine($"NG NbOfficial {name} serialize: [{Convert.ToHexString(actual)}] expected [{Convert.ToHexString(expected)}]");
        }

        var writer = new ArrayBufferWriter<byte>();
        serializeWriter(writer);
        if (!writer.WrittenSpan.SequenceEqual(expected))
        {
            ok = false;
            Console.WriteLine($"NG NbOfficial {name} serialize(IBufferWriter): [{Convert.ToHexString(writer.WrittenSpan)}] expected [{Convert.ToHexString(expected)}]");
        }

        for (int splitAt = 0; splitAt <= expected.Length; splitAt++)
        {
            var sequence = splitAt == expected.Length
                ? new ReadOnlySequence<byte>(expected) // contiguous single segment
                : NbSequenceSegment.CreateSplit(expected, splitAt);
            var (someInt, someString) = deserialize(sequence);
            if (someInt != 42 || someString != "Hello, World!")
            {
                ok = false;
                Console.WriteLine($"NG NbOfficial {name} deserialize splitAt={splitAt}: ({someInt}, {someString})");
            }
        }
    }
    return ok;
}

// the pooled candidate must produce sequence-identical stacks to the shipping formatter,
// on both the fresh and the populate path (including the rented-slot-never-a-populate-target rule)
static bool VerifyStackPool()
{
    var ok = true;
    var defaultOptions = new MessagePack.MessagePackSerializerOptions(new MessagePack.MessagePackFormatterResolver(
        [MessagePack.BuiltInFormatterFactory.Instance, MessagePack.GenericFormatterFactory.Instance]));
    var pooledIntOptions = new MessagePack.MessagePackSerializerOptions(new MessagePack.MessagePackFormatterResolver(
        [new PooledStackFormatterFactory<int>(), MessagePack.BuiltInFormatterFactory.Instance, MessagePack.GenericFormatterFactory.Instance]));
    var pooledStringOptions = new MessagePack.MessagePackSerializerOptions(new MessagePack.MessagePackFormatterResolver(
        [new PooledStackFormatterFactory<string>(), MessagePack.BuiltInFormatterFactory.Instance, MessagePack.GenericFormatterFactory.Instance]));

    foreach (var n in new[] { 0, 1, 2, 16, 17, 1000 })
    {
        var ints = new Stack<int>(Enumerable.Range(0, n).Select(i => i * 31 - 7));
        var intPayload = MessagePack.MessagePackSerializer.Serialize(ints, defaultOptions);
        var intExpected = MessagePack.MessagePackSerializer.Deserialize<Stack<int>?>(intPayload, defaultOptions)!;
        var intFresh = MessagePack.MessagePackSerializer.Deserialize<Stack<int>?>(intPayload, pooledIntOptions)!;
        var intPopulated = new Stack<int>([123]);
        var intTarget = intPopulated;
        MessagePack.MessagePackSerializer.Deserialize(intPayload, ref intTarget, pooledIntOptions);
        if (!intFresh.SequenceEqual(intExpected) || !ReferenceEquals(intTarget, intPopulated) || !intTarget!.SequenceEqual(intExpected))
        {
            ok = false;
            Console.WriteLine($"NG StackPool int n={n}");
        }

        var strings = new Stack<string>(Enumerable.Range(0, n).Select(i => $"s{i}"));
        var strPayload = MessagePack.MessagePackSerializer.Serialize(strings, defaultOptions);
        var strExpected = MessagePack.MessagePackSerializer.Deserialize<Stack<string>?>(strPayload, defaultOptions)!;
        var strFresh = MessagePack.MessagePackSerializer.Deserialize<Stack<string>?>(strPayload, pooledStringOptions)!;
        Stack<string>? strTarget = new Stack<string>(["zzz"]);
        MessagePack.MessagePackSerializer.Deserialize(strPayload, ref strTarget, pooledStringOptions);
        if (!strFresh.SequenceEqual(strExpected) || !strTarget!.SequenceEqual(strExpected))
        {
            ok = false;
            Console.WriteLine($"NG StackPool string n={n}");
        }
    }
    return ok;
}

// the two candidate loops (Indexer / SlotCondClear) must produce dictionaries equal to the
// shipping DictionaryFormatter's output on fresh, populate (reused instance must survive by
// reference and lose its stale entries), and duplicate-key (last-wins) payloads
static bool VerifyDictSlotWrite()
{
    var ok = true;

    var shipping = new MessagePack.MessagePackSerializerOptions(new MessagePack.MessagePackFormatterResolver(
        [new BigValFormatterFactory(), MessagePack.BuiltInFormatterFactory.Instance, MessagePack.GenericFormatterFactory.Instance]));
    var variants = new (string Name, MessagePack.MessagePackSerializerOptions IntOptions, MessagePack.MessagePackSerializerOptions BigOptions, MessagePack.MessagePackSerializerOptions StrOptions)[]
    {
        ("Shipping", shipping, shipping, shipping),
        ("Indexer",
            new MessagePack.MessagePackSerializerOptions(new MessagePack.MessagePackFormatterResolver([new VariantDictionaryFormatterFactory<int, int>(DictLoopVariant.Indexer), MessagePack.BuiltInFormatterFactory.Instance, MessagePack.GenericFormatterFactory.Instance])),
            new MessagePack.MessagePackSerializerOptions(new MessagePack.MessagePackFormatterResolver([new VariantDictionaryFormatterFactory<int, BigVal>(DictLoopVariant.Indexer), new BigValFormatterFactory(), MessagePack.BuiltInFormatterFactory.Instance, MessagePack.GenericFormatterFactory.Instance])),
            new MessagePack.MessagePackSerializerOptions(new MessagePack.MessagePackFormatterResolver([new VariantDictionaryFormatterFactory<string, string>(DictLoopVariant.Indexer), MessagePack.BuiltInFormatterFactory.Instance, MessagePack.GenericFormatterFactory.Instance]))),
        ("SlotCondClear",
            new MessagePack.MessagePackSerializerOptions(new MessagePack.MessagePackFormatterResolver([new VariantDictionaryFormatterFactory<int, int>(DictLoopVariant.SlotCondClear), MessagePack.BuiltInFormatterFactory.Instance, MessagePack.GenericFormatterFactory.Instance])),
            new MessagePack.MessagePackSerializerOptions(new MessagePack.MessagePackFormatterResolver([new VariantDictionaryFormatterFactory<int, BigVal>(DictLoopVariant.SlotCondClear), new BigValFormatterFactory(), MessagePack.BuiltInFormatterFactory.Instance, MessagePack.GenericFormatterFactory.Instance])),
            new MessagePack.MessagePackSerializerOptions(new MessagePack.MessagePackFormatterResolver([new VariantDictionaryFormatterFactory<string, string>(DictLoopVariant.SlotCondClear), MessagePack.BuiltInFormatterFactory.Instance, MessagePack.GenericFormatterFactory.Instance]))),
    };

    foreach (var n in new[] { 0, 1, 2, 15, 16, 17, 1000 })
    {
        var rand = new Random(42);
        var ints = new Dictionary<int, int>(n);
        var bigs = new Dictionary<int, BigVal>(n);
        var strs = new Dictionary<string, string>(n);
        for (int i = 0; i < n; i++)
        {
            ints[i * 31 - 7] = rand.Next();
            bigs[i * 31 - 7] = new BigVal { A = rand.NextInt64(), B = rand.NextInt64(), C = rand.NextInt64(), D = rand.NextInt64() };
            strs[$"key{i}"] = $"value{i}";
        }
        var intPayload = MessagePack.MessagePackSerializer.Serialize(ints, shipping);
        var bigPayload = MessagePack.MessagePackSerializer.Serialize(bigs, shipping);
        var strPayload = MessagePack.MessagePackSerializer.Serialize(strs, shipping);

        foreach (var (name, intOptions, bigOptions, strOptions) in variants)
        {
            // fresh
            var intFresh = MessagePack.MessagePackSerializer.Deserialize<Dictionary<int, int>?>(intPayload, intOptions)!;
            var bigFresh = MessagePack.MessagePackSerializer.Deserialize<Dictionary<int, BigVal>?>(bigPayload, bigOptions)!;
            var strFresh = MessagePack.MessagePackSerializer.Deserialize<Dictionary<string, string>?>(strPayload, strOptions)!;
            if (!DictEquals(intFresh, ints) || !DictEquals(bigFresh, bigs) || !DictEquals(strFresh, strs))
            {
                ok = false;
                Console.WriteLine($"NG DictSlotWrite {name} n={n} fresh");
            }

            // populate: stale entries must vanish, instance must be reused. The shipping formatter follows the
            // hash-flooding rule (since eb77e720, README): a default-comparer target whose key type has a resistant
            // comparer (int here) is replaced by a fresh dictionary; string on .NET 9+ has none, so it is reused.
            // The Indexer/SlotCondClear rows predate that rule and always reuse
            var intTarget = new Dictionary<int, int> { [-999] = 1, [-998] = 2 };
            var intPopulated = intTarget;
            MessagePack.MessagePackSerializer.Deserialize(intPayload, ref intPopulated, intOptions);
            var bigTarget = new Dictionary<int, BigVal> { [-999] = new BigVal { A = 1 } };
            var bigPopulated = bigTarget;
            MessagePack.MessagePackSerializer.Deserialize(bigPayload, ref bigPopulated, bigOptions);
            var strTarget = new Dictionary<string, string> { ["stale"] = "x" };
            var strPopulated = strTarget;
            MessagePack.MessagePackSerializer.Deserialize(strPayload, ref strPopulated, strOptions);
            if (ReferenceEquals(intPopulated, intTarget) != ExpectReuse(name, intTarget) || !DictEquals(intPopulated!, ints)
                || ReferenceEquals(bigPopulated, bigTarget) != ExpectReuse(name, bigTarget) || !DictEquals(bigPopulated!, bigs)
                || ReferenceEquals(strPopulated, strTarget) != ExpectReuse(name, strTarget) || !DictEquals(strPopulated!, strs))
            {
                ok = false;
                Console.WriteLine($"NG DictSlotWrite {name} n={n} populate");
            }
        }
    }

    // duplicate key: fixmap(2) { 1: 10, 1: 20 } — a data error the shipping formatter rejects;
    // the Indexer/SlotCondClear rows are preserved historical loop shapes that predate the
    // rejection decision and stay last-win
    byte[] dupPayload = [0x82, 0x01, 0x0a, 0x01, 0x14];
    foreach (var (name, intOptions, _, _) in variants)
    {
        if (name == "Shipping")
        {
            try
            {
                MessagePack.MessagePackSerializer.Deserialize<Dictionary<int, int>?>(dupPayload, intOptions);
                ok = false;
                Console.WriteLine($"NG DictSlotWrite {name} duplicate-key: expected MessagePackSerializationException");
            }
            catch (MessagePack.MessagePackSerializationException)
            {
            }
            continue;
        }
        var dup = MessagePack.MessagePackSerializer.Deserialize<Dictionary<int, int>?>(dupPayload, intOptions)!;
        if (dup.Count != 1 || !dup.TryGetValue(1, out var dv) || dv != 20)
        {
            ok = false;
            Console.WriteLine($"NG DictSlotWrite {name} duplicate-key: count={dup.Count} value={(dup.TryGetValue(1, out var v2) ? v2 : -1)}");
        }
    }
    return ok;

    static bool ExpectReuse<TKey, TValue>(string name, Dictionary<TKey, TValue> target)
        where TKey : notnull
        => name != "Shipping"
            || !MessagePack.HashFloodingResistantEqualityComparer.ReplacesDefault(MessagePack.HashFloodingResistantEqualityComparer.Get<TKey>(), target.Comparer);

    static bool DictEquals<TKey, TValue>(Dictionary<TKey, TValue> actual, Dictionary<TKey, TValue> expected)
        where TKey : notnull
    {
        if (actual.Count != expected.Count)
        {
            return false;
        }
        foreach (var (k, v) in expected)
        {
            if (!actual.TryGetValue(k, out var av) || !EqualityComparer<TValue>.Default.Equals(av, v))
            {
                return false;
            }
        }
        return true;
    }
}

static bool VerifyLinkedListWalk()
{
    var ok = true;
    foreach (var n in new[] { 0, 1, 2, 100, 1000 })
    {
        var b = new LinkedListWalkBenchmark { N = n };
        b.Setup();
        var expected = b.ForEachEnumerator();
        var actual = b.NodeWalk();
        if (actual != expected)
        {
            ok = false;
            Console.WriteLine($"NG LinkedListWalk N={n} NodeWalk: {actual} (expected {expected})");
        }
    }
    return ok;
}

static bool VerifySum()
{
    var ok = true;
    foreach (var n in new[] { 0, 1, 3, 7, 8, 15, 16, 17, 63, 64, 65, 100, 127, 128, 129, 1000 })
    {
        var b = new SumBenchmark { N = n };
        b.Setup();
        var expected = b.ForLoop();
        var results = new Dictionary<string, int>
        {
            [nameof(b.ForEachLoop)] = b.ForEachLoop(),
            [nameof(b.LinqSum)] = b.LinqSum(),
            [nameof(b.VectorSimd)] = b.VectorSimd(),
            [nameof(b.TensorPrimitivesSum)] = b.TensorPrimitivesSum(),
            [nameof(b.VectorRef)] = b.VectorRef(),
            [nameof(b.Vector512Unrolled)] = b.Vector512Unrolled(),
            [nameof(b.Vector512Final)] = b.Vector512Final(),
        };
        foreach (var (name, actual) in results)
        {
            if (actual != expected)
            {
                ok = false;
                Console.WriteLine($"NG Sum N={n} {name}: {actual} (expected {expected})");
            }
        }
    }
    return ok;
}

static bool VerifyTryWriteInt32()
{
    var ok = true;

    // known-answer vectors pin down the reference implementation itself
    var known = new (int Value, byte[] Expected)[]
    {
        (0, [0x00]), (1, [0x01]), (127, [0x7f]),
        (128, [0xcc, 0x80]), (255, [0xcc, 0xff]),
        (256, [0xcd, 0x01, 0x00]), (65535, [0xcd, 0xff, 0xff]),
        (65536, [0xce, 0x00, 0x01, 0x00, 0x00]), (int.MaxValue, [0xce, 0x7f, 0xff, 0xff, 0xff]),
        (-1, [0xff]), (-32, [0xe0]),
        (-33, [0xd0, 0xdf]), (-128, [0xd0, 0x80]),
        (-129, [0xd1, 0xff, 0x7f]), (-32768, [0xd1, 0x80, 0x00]),
        (-32769, [0xd2, 0xff, 0xff, 0x7f, 0xff]), (int.MinValue, [0xd2, 0x80, 0x00, 0x00, 0x00]),
    };
    Span<byte> reference = stackalloc byte[5];
    foreach (var (v, expected) in known)
    {
        reference.Clear();
        if (!MessagePackPrimitives.TryWriteInt32Cascade(reference, v, out var w)
            || w != expected.Length
            || !reference[..w].SequenceEqual(expected))
        {
            ok = false;
            Console.WriteLine($"NG TryWriteInt32 known-answer value={v}: got [{string.Join(",", reference[..w].ToArray().Select(x => $"{x:x2}"))}] expected [{string.Join(",", expected.Select(x => $"{x:x2}"))}]");
        }
    }

    var candidates = new (string Name, TryWriteInt32Delegate Fn)[]
    {
        ("CascadeUnsafe", MessagePackPrimitives.TryWriteInt32CascadeUnsafe),
        ("FixintFirst", MessagePackPrimitives.TryWriteInt32FixintFirst),
        ("BranchlessTable", MessagePackPrimitives.TryWriteInt32BranchlessTable),
        ("Branchless2", MessagePackPrimitives.TryWriteInt32Branchless2),
        ("Hybrid", MessagePackPrimitives.TryWriteInt32Hybrid),
    };

    // boundary neighborhoods + random values, cross-checked against the reference.
    // candidates may write scratch bytes beyond bytesWritten (within destination),
    // so only the first bytesWritten bytes are compared.
    var testValues = new List<int>();
    int[] boundaries = [0, 127, 128, 255, 256, 65535, 65536, int.MaxValue, -1, -32, -33, -128, -129, -32768, -32769, int.MinValue];
    foreach (var b in boundaries)
    {
        for (int d = -2; d <= 2; d++)
        {
            testValues.Add(unchecked(b + d));
        }
    }
    var rand = new Random(42);
    for (int i = 0; i < 100_000; i++)
    {
        testValues.Add(rand.Next(int.MinValue, int.MaxValue));
    }

    Span<byte> actual = stackalloc byte[5];
    foreach (var v in testValues)
    {
        MessagePackPrimitives.TryWriteInt32Cascade(reference, v, out var expectedLen);
        foreach (var (name, fn) in candidates)
        {
            // full-size destination
            actual.Clear();
            if (!fn(actual, v, out var len) || len != expectedLen || !actual[..len].SequenceEqual(reference[..expectedLen]))
            {
                ok = false;
                Console.WriteLine($"NG TryWriteInt32 {name} value={v}: len={len} (expected {expectedLen})");
            }
            // tight destination (exactly the required bytes)
            actual.Clear();
            if (!fn(actual[..expectedLen], v, out len) || len != expectedLen || !actual[..len].SequenceEqual(reference[..expectedLen]))
            {
                ok = false;
                Console.WriteLine($"NG TryWriteInt32 {name} value={v} tight destination failed");
            }
            // too-short destinations must return false
            for (int shortLen = 0; shortLen < expectedLen; shortLen++)
            {
                if (fn(actual[..shortLen], v, out _))
                {
                    ok = false;
                    Console.WriteLine($"NG TryWriteInt32 {name} value={v} destLen={shortLen} returned true");
                }
            }
        }
    }
    return ok;
}

static bool VerifyTryReadInt32()
{
    var ok = true;
    var readers = new (string Name, TryReadInt32Delegate Fn)[]
    {
        ("Cascade", MessagePackPrimitives.TryReadInt32Cascade),
        ("Branchless", MessagePackPrimitives.TryReadInt32Branchless),
        ("Branchless2", MessagePackPrimitives.TryReadInt32Branchless2),
        ("Branchless3", MessagePackPrimitives.TryReadInt32Branchless3),
        ("Hybrid", MessagePackPrimitives.TryReadInt32Hybrid),
    };

    // roundtrip: whatever the (already verified) writer emits must read back identically
    var testValues = new List<int>();
    int[] boundaries = [0, 127, 128, 255, 256, 65535, 65536, int.MaxValue, -1, -32, -33, -128, -129, -32768, -32769, int.MinValue];
    foreach (var b in boundaries)
    {
        for (int d = -2; d <= 2; d++)
        {
            testValues.Add(unchecked(b + d));
        }
    }
    var rand = new Random(42);
    for (int i = 0; i < 100_000; i++)
    {
        testValues.Add(rand.Next(int.MinValue, int.MaxValue));
    }

    Span<byte> buf = stackalloc byte[5];
    foreach (var v in testValues)
    {
        buf.Clear();
        MessagePackPrimitives.TryWriteInt32Cascade(buf, v, out var written);
        foreach (var (name, fn) in readers)
        {
            // full 5-byte source (fast path)
            if (!fn(buf, out var value, out var consumed) || value != v || consumed != written)
            {
                ok = false;
                Console.WriteLine($"NG TryReadInt32 {name} roundtrip value={v}: got {value} consumed={consumed} (expected consumed {written})");
            }
            // tight source (exactly the message; branchless falls back for len < 5)
            if (!fn(buf[..written], out value, out consumed) || value != v || consumed != written)
            {
                ok = false;
                Console.WriteLine($"NG TryReadInt32 {name} tight source value={v}");
            }
            // truncated sources must return false
            for (int shortLen = 0; shortLen < written; shortLen++)
            {
                if (fn(buf[..shortLen], out _, out _))
                {
                    ok = false;
                    Console.WriteLine($"NG TryReadInt32 {name} value={v} srcLen={shortLen} returned true");
                }
            }
        }
    }

    // non-integer format codes must return false (cf/d3 are now valid wide formats, tested below)
    byte[] invalidCodes = [0x80, 0x8f, 0x90, 0x9f, 0xa0, 0xbf, 0xc0, 0xc1, 0xc2, 0xc3, 0xc4, 0xca, 0xcb, 0xd4, 0xd9, 0xdc, 0xde, 0xdf];
    foreach (var code in invalidCodes)
    {
        buf.Clear();
        buf[0] = code;
        foreach (var (name, fn) in readers)
        {
            if (fn(buf, out _, out _))
            {
                ok = false;
                Console.WriteLine($"NG TryReadInt32 {name} code=0x{code:x2} returned true");
            }
        }
    }

    // uint32 above int.MaxValue must return false; exactly int.MaxValue must succeed
    byte[] overflow = [0xce, 0x80, 0x00, 0x00, 0x00];
    byte[] maxOk = [0xce, 0x7f, 0xff, 0xff, 0xff];
    foreach (var (name, fn) in readers)
    {
        if (fn(overflow, out _, out _))
        {
            ok = false;
            Console.WriteLine($"NG TryReadInt32 {name} uint32 overflow returned true");
        }
        if (!fn(maxOk, out var value, out var consumed) || value != int.MaxValue || consumed != 5)
        {
            ok = false;
            Console.WriteLine($"NG TryReadInt32 {name} uint32 int.MaxValue failed");
        }
    }

    // ---- DecodeResult (enum) candidate: same values through the 4-category contract ----
    {
        Span<byte> b = stackalloc byte[5];
        foreach (var v in testValues)
        {
            b.Clear();
            MessagePackPrimitives.TryWriteInt32Cascade(b, v, out var written);

            // full window: Success with exact value/length
            if (MessagePackPrimitives.TryReadInt32Dr(b, out var dv, out var dc) != MessagePackPrimitives.DecodeResult.Success
                || dv != v || dc != written)
            {
                ok = false;
                Console.WriteLine($"NG TryReadInt32Dr roundtrip value={v}");
            }
            // tight window: still Success
            if (MessagePackPrimitives.TryReadInt32Dr(b[..written], out dv, out dc) != MessagePackPrimitives.DecodeResult.Success
                || dv != v || dc != written)
            {
                ok = false;
                Console.WriteLine($"NG TryReadInt32Dr tight value={v}");
            }
            // truncated: InsufficientBuffer with consumed 0
            for (int shortLen = 0; shortLen < written; shortLen++)
            {
                if (MessagePackPrimitives.TryReadInt32Dr(b[..shortLen], out _, out dc) != MessagePackPrimitives.DecodeResult.InsufficientBuffer
                    || dc != 0)
                {
                    ok = false;
                    Console.WriteLine($"NG TryReadInt32Dr truncated value={v} srcLen={shortLen}");
                }
            }
        }

        // invalid codes: TokenMismatch with consumed 0 (regardless of window size)
        byte[] drInvalid = [0x80, 0x8f, 0x90, 0x9f, 0xa0, 0xbf, 0xc0, 0xc1, 0xc2, 0xc3, 0xc4, 0xca, 0xcb, 0xd4, 0xd9, 0xdc, 0xde, 0xdf];
        foreach (var code in drInvalid)
        {
            b.Clear();
            b[0] = code;
            if (MessagePackPrimitives.TryReadInt32Dr(b, out _, out var dc) != MessagePackPrimitives.DecodeResult.TokenMismatch || dc != 0)
            {
                ok = false;
                Console.WriteLine($"NG TryReadInt32Dr invalid code=0x{code:x2} (full window)");
            }
            if (MessagePackPrimitives.TryReadInt32Dr(b[..1], out _, out dc) != MessagePackPrimitives.DecodeResult.TokenMismatch || dc != 0)
            {
                ok = false;
                Console.WriteLine($"NG TryReadInt32Dr invalid code=0x{code:x2} (careful window)");
            }
        }

        // uint32 above int.MaxValue: ValueOutOfRange with the true length (skippable)
        byte[] drOverflow = [0xce, 0x80, 0x00, 0x00, 0x00];
        if (MessagePackPrimitives.TryReadInt32Dr(drOverflow, out _, out var doc) != MessagePackPrimitives.DecodeResult.ValueOutOfRange || doc != 5)
        {
            ok = false;
            Console.WriteLine("NG TryReadInt32Dr uint32 overflow category");
        }

        // wide formats: in-range Success(9), out-of-range ValueOutOfRange(9), truncated Insufficient
        Span<byte> w9 = stackalloc byte[9];
        w9[0] = 0xd3;
        BinaryPrimitives.WriteInt64BigEndian(w9[1..], int.MinValue);
        if (MessagePackPrimitives.TryReadInt32Dr(w9, out var wv, out doc) != MessagePackPrimitives.DecodeResult.Success || wv != int.MinValue || doc != 9)
        {
            ok = false;
            Console.WriteLine("NG TryReadInt32Dr wide in-range");
        }
        BinaryPrimitives.WriteInt64BigEndian(w9[1..], long.MaxValue);
        if (MessagePackPrimitives.TryReadInt32Dr(w9, out _, out doc) != MessagePackPrimitives.DecodeResult.ValueOutOfRange || doc != 9)
        {
            ok = false;
            Console.WriteLine("NG TryReadInt32Dr wide out-of-range");
        }
        w9[0] = 0xcf;
        BinaryPrimitives.WriteUInt64BigEndian(w9[1..], ulong.MaxValue); // -1 as long: the sign trap
        if (MessagePackPrimitives.TryReadInt32Dr(w9, out _, out doc) != MessagePackPrimitives.DecodeResult.ValueOutOfRange || doc != 9)
        {
            ok = false;
            Console.WriteLine("NG TryReadInt32Dr uint64 sign-trap category");
        }
        for (int shortLen = 1; shortLen < 9; shortLen++)
        {
            if (MessagePackPrimitives.TryReadInt32Dr(w9[..shortLen], out _, out doc) != MessagePackPrimitives.DecodeResult.InsufficientBuffer || doc != 0)
            {
                ok = false;
                Console.WriteLine($"NG TryReadInt32Dr wide truncated srcLen={shortLen}");
            }
        }
    }

    // wide formats int64(d3)/uint64(cf): non-minimal but legal encodings, accepted when in range
    Span<byte> wide = stackalloc byte[9];
    long[] wideInRange = [0, 1, -1, 42, -42, 127, 128, -32, -33, 65536, int.MaxValue, int.MinValue];
    foreach (var v in wideInRange)
    {
        wide[0] = 0xd3;
        BinaryPrimitives.WriteInt64BigEndian(wide[1..], v);
        foreach (var (name, fn) in readers)
        {
            if (!fn(wide, out var value, out var consumed) || value != (int)v || consumed != 9)
            {
                ok = false;
                Console.WriteLine($"NG TryReadInt32 {name} int64 wide value={v}");
            }
            // truncated wide messages must return false
            for (int shortLen = 1; shortLen < 9; shortLen++)
            {
                if (fn(wide[..shortLen], out _, out _))
                {
                    ok = false;
                    Console.WriteLine($"NG TryReadInt32 {name} int64 wide value={v} srcLen={shortLen} returned true");
                }
            }
        }
        if (v >= 0)
        {
            wide[0] = 0xcf;
            BinaryPrimitives.WriteUInt64BigEndian(wide[1..], (ulong)v);
            foreach (var (name, fn) in readers)
            {
                if (!fn(wide, out var value, out var consumed) || value != (int)v || consumed != 9)
                {
                    ok = false;
                    Console.WriteLine($"NG TryReadInt32 {name} uint64 wide value={v}");
                }
            }
        }
    }
    // out of int32 range must return false. ulong.MaxValue is the trap: reinterpreted
    // as long it is -1, which fits int32 — the sign check must catch it
    (byte Code, ulong Raw)[] wideOutOfRange =
    [
        (0xd3, 2147483648UL), (0xd3, unchecked((ulong)-2147483649L)),
        (0xd3, long.MaxValue), (0xd3, unchecked((ulong)long.MinValue)),
        (0xcf, 2147483648UL), (0xcf, 4294967296UL), (0xcf, long.MaxValue),
        (0xcf, 0x8000000000000000UL), (0xcf, ulong.MaxValue),
    ];
    foreach (var (codeByte, raw) in wideOutOfRange)
    {
        wide[0] = codeByte;
        BinaryPrimitives.WriteUInt64BigEndian(wide[1..], raw);
        foreach (var (name, fn) in readers)
        {
            if (fn(wide, out _, out _))
            {
                ok = false;
                Console.WriteLine($"NG TryReadInt32 {name} wide out-of-range code=0x{codeByte:x2} raw=0x{raw:x16} returned true");
            }
        }
    }
    return ok;
}

static bool VerifyUtf8Transcode()
{
    var ok = true;
    var candidates = new (string Name, WriteStringDelegate Fn)[]
    {
        ("GetBytes", Utf8TranscodeBenchmark.WriteStringGetBytes),
        ("TryGetBytes", Utf8TranscodeBenchmark.WriteStringTryGetBytes),
        ("FromUtf16", Utf8TranscodeBenchmark.WriteStringFromUtf16),
    };

    // char lengths around every header-class boundary, both the byteCount == length side
    // (ascii) and the straddle zones where 3*length crosses a class (japanese)
    int[] lengths = [0, 1, 10, 11, 12, 31, 32, 63, 85, 86, 127, 128, 255, 256, 21845, 21846, 65535, 65536];
    var contents = new (string Name, Func<int, string> Make)[]
    {
        ("Ascii", n => new string('x', n)),
        ("Japanese", n => new string('あ', n)),
        ("Mixed", n => string.Create(n, 0, (span, _) => { for (int i = 0; i < span.Length; i++) span[i] = (i % 3 == 0) ? 'あ' : 'x'; })),
        // lone surrogates: both APIs must agree on U+FFFD replacement
        ("LoneSurrogate", n => string.Create(n, 0, (span, _) => { for (int i = 0; i < span.Length; i++) span[i] = (i % 5 == 2) ? '\ud800' : 'x'; })),
    };

    foreach (var length in lengths)
    {
        foreach (var (contentName, make) in contents)
        {
            var value = make(length);
            var expected = new byte[3 * length + 5];
            var expectedLen = MessagePack.MessagePackPrimitives.UnsafeWriteString(ref MemoryMarshal.GetArrayDataReference(expected), value);
            foreach (var (name, fn) in candidates)
            {
                var actual = new byte[3 * length + 5];
                var actualLen = fn(ref MemoryMarshal.GetArrayDataReference(actual), value);
                if (actualLen != expectedLen || !actual.AsSpan(0, actualLen).SequenceEqual(expected.AsSpan(0, expectedLen)))
                {
                    ok = false;
                    Console.WriteLine($"NG Utf8Transcode {name} length={length} content={contentName}: len={actualLen} (expected {expectedLen})");
                }
            }
        }
    }
    return ok;
}

static bool VerifyNarrowWrite()
{
    var ok = true;

    // exhaustive: every byte value against the current UnsafeWriteUInt32 routing.
    // sentinel bytes past each candidate's contract window (2 bytes) must stay untouched.
    var byteCandidates = new (string Name, WriteByteDelegate Fn, int Window)[]
    {
        ("ByteHybrid", NarrowWriteByteBenchmark.WriteByteHybrid, 2),
        ("ByteTernary", NarrowWriteByteBenchmark.WriteByteTernary, 2),
        ("UnsafeWriteByte", (ref byte d, byte v) => MessagePack.MessagePackPrimitives.UnsafeWriteByte(ref d, v), 2),
    };
    Span<byte> reference = stackalloc byte[8];
    Span<byte> actual = stackalloc byte[8];
    for (int v = 0; v <= byte.MaxValue; v++)
    {
        reference.Fill(0xAA);
        var expectedLen = MessagePack.MessagePackPrimitives.UnsafeWriteUInt32(ref reference[0], (byte)v);
        foreach (var (name, fn, window) in byteCandidates)
        {
            actual.Fill(0xAA);
            var len = fn(ref actual[0], (byte)v);
            if (len != expectedLen || !actual[..len].SequenceEqual(reference[..expectedLen]))
            {
                ok = false;
                Console.WriteLine($"NG NarrowWrite {name} value={v}: len={len} (expected {expectedLen})");
            }
            if (actual[window..].IndexOfAnyExcept((byte)0xAA) >= 0)
            {
                ok = false;
                Console.WriteLine($"NG NarrowWrite {name} value={v}: wrote beyond {window}-byte window");
            }
        }
    }

    // exhaustive: every sbyte value against the current UnsafeWriteInt32 routing, 2-byte window
    var sbyteCandidates = new (string Name, WriteSByteDelegate Fn, int Window)[]
    {
        ("SByteHybrid", NarrowWriteSByteBenchmark.WriteSByteHybrid, 2),
        ("UnsafeWriteSByte", (ref byte d, sbyte v) => MessagePack.MessagePackPrimitives.UnsafeWriteSByte(ref d, v), 2),
    };
    for (int v = sbyte.MinValue; v <= sbyte.MaxValue; v++)
    {
        reference.Fill(0xAA);
        var expectedLen = MessagePack.MessagePackPrimitives.UnsafeWriteInt32(ref reference[0], (sbyte)v);
        foreach (var (name, fn, window) in sbyteCandidates)
        {
            actual.Fill(0xAA);
            var len = fn(ref actual[0], (sbyte)v);
            if (len != expectedLen || !actual[..len].SequenceEqual(reference[..expectedLen]))
            {
                ok = false;
                Console.WriteLine($"NG NarrowWrite {name} value={v}: len={len} (expected {expectedLen})");
            }
            if (actual[window..].IndexOfAnyExcept((byte)0xAA) >= 0)
            {
                ok = false;
                Console.WriteLine($"NG NarrowWrite {name} value={v}: wrote beyond {window}-byte window");
            }
        }
    }

    // exhaustive: every short value, 3-byte window
    var shortCandidates = new (string Name, WriteInt16Delegate Fn, int Window)[]
    {
        ("Int16TableMini", NarrowWriteInt16Benchmark.WriteInt16TableMini, 3),
        ("Int16HybridSignSplit", NarrowWriteInt16Benchmark.WriteInt16HybridSignSplit, 3),
        ("UnsafeWriteInt16", (ref byte d, short v) => MessagePack.MessagePackPrimitives.UnsafeWriteInt16(ref d, v), 3),
    };
    for (int v = short.MinValue; v <= short.MaxValue; v++)
    {
        reference.Fill(0xAA);
        var expectedLen = MessagePack.MessagePackPrimitives.UnsafeWriteInt32(ref reference[0], (short)v);
        foreach (var (name, fn, window) in shortCandidates)
        {
            actual.Fill(0xAA);
            var len = fn(ref actual[0], (short)v);
            if (len != expectedLen || !actual[..len].SequenceEqual(reference[..expectedLen]))
            {
                ok = false;
                Console.WriteLine($"NG NarrowWrite {name} value={v}: len={len} (expected {expectedLen})");
            }
            if (actual[window..].IndexOfAnyExcept((byte)0xAA) >= 0)
            {
                ok = false;
                Console.WriteLine($"NG NarrowWrite {name} value={v}: wrote beyond {window}-byte window");
            }
        }
    }

    // exhaustive: every ushort value, 3-byte window
    var ushortCandidates = new (string Name, WriteUInt16Delegate Fn, int Window)[]
    {
        ("UInt16Hybrid", NarrowWriteUInt16Benchmark.WriteUInt16Hybrid, 3),
        ("UInt16Ternary", NarrowWriteUInt16Benchmark.WriteUInt16Ternary, 3),
        ("UnsafeWriteUInt16", (ref byte d, ushort v) => MessagePack.MessagePackPrimitives.UnsafeWriteUInt16(ref d, v), 3),
    };
    for (int v = 0; v <= ushort.MaxValue; v++)
    {
        reference.Fill(0xAA);
        var expectedLen = MessagePack.MessagePackPrimitives.UnsafeWriteUInt32(ref reference[0], (ushort)v);
        foreach (var (name, fn, window) in ushortCandidates)
        {
            actual.Fill(0xAA);
            var len = fn(ref actual[0], (ushort)v);
            if (len != expectedLen || !actual[..len].SequenceEqual(reference[..expectedLen]))
            {
                ok = false;
                Console.WriteLine($"NG NarrowWrite {name} value={v}: len={len} (expected {expectedLen})");
            }
            if (actual[window..].IndexOfAnyExcept((byte)0xAA) >= 0)
            {
                ok = false;
                Console.WriteLine($"NG NarrowWrite {name} value={v}: wrote beyond {window}-byte window");
            }
        }
    }
    return ok;
}

static bool VerifyExtTimestampWrite()
{
    var ok = true;
    Span<byte> reference = stackalloc byte[24];
    Span<byte> actual = stackalloc byte[24];

    // ---- ext header ----

    // known-answer vectors pin down the cascade reference itself
    var extKnown = new (int DataLength, sbyte TypeCode, byte[] Expected)[]
    {
        (1, 5, [0xd4, 0x05]),
        (2, -1, [0xd5, 0xff]),
        (4, 127, [0xd6, 0x7f]),
        (8, -128, [0xd7, 0x80]),
        (16, 1, [0xd8, 0x01]),
        (0, 3, [0xc7, 0x00, 0x03]),
        (3, 7, [0xc7, 0x03, 0x07]),
        (17, -1, [0xc7, 0x11, 0xff]),
        (255, 2, [0xc7, 0xff, 0x02]),
        (256, 2, [0xc8, 0x01, 0x00, 0x02]),
        (65535, -5, [0xc8, 0xff, 0xff, 0xfb]),
        (65536, 9, [0xc9, 0x00, 0x01, 0x00, 0x00, 0x09]),
        (int.MaxValue, -1, [0xc9, 0x7f, 0xff, 0xff, 0xff, 0xff]),
    };
    foreach (var (dataLength, typeCode, expected) in extKnown)
    {
        reference.Clear();
        var w = ExtHeaderWriteBenchmark.WriteExtHeaderCascade(ref reference[0], typeCode, dataLength);
        if (w != expected.Length || !reference[..w].SequenceEqual(expected))
        {
            ok = false;
            Console.WriteLine($"NG ExtHeader known-answer dataLength={dataLength}: got [{string.Join(",", reference[..w].ToArray().Select(x => $"{x:x2}"))}] expected [{string.Join(",", expected.Select(x => $"{x:x2}"))}]");
        }
    }

    var extCandidates = new (string Name, WriteExtHeaderDelegate Fn)[]
    {
        ("Hybrid", ExtHeaderWriteBenchmark.WriteExtHeaderHybrid),
        ("Branchless", ExtHeaderWriteBenchmark.WriteExtHeaderBranchless),
        ("Library", (ref byte d, sbyte t, int l) => MessagePack.MessagePackPrimitives.UnsafeWriteExtHeader(ref d, t, l)),
    };

    // every length 0..40 (all fixext members and their neighbors), format boundaries, random
    var extLengths = new List<int>();
    for (int i = 0; i <= 40; i++) extLengths.Add(i);
    extLengths.AddRange([63, 64, 65, 127, 128, 129, 254, 255, 256, 257, 1000, 4095, 4096,
        65534, 65535, 65536, 65537, 1 << 20, (1 << 20) + 3, int.MaxValue - 1, int.MaxValue]);
    var rand = new Random(42);
    for (int i = 0; i < 100_000; i++)
    {
        extLengths.Add(rand.Next(int.MaxValue));
    }
    sbyte[] typeCodes = [-128, -1, 0, 1, 42, 127];

    foreach (var dataLength in extLengths)
    {
        var typeCode = typeCodes[rand.Next(typeCodes.Length)];
        reference.Fill(0xAA);
        var expectedLen = ExtHeaderWriteBenchmark.WriteExtHeaderCascade(ref reference[0], typeCode, dataLength);
        foreach (var (name, fn) in extCandidates)
        {
            actual.Fill(0xAA);
            var len = fn(ref actual[0], typeCode, dataLength);
            if (len != expectedLen || !actual[..len].SequenceEqual(reference[..expectedLen]))
            {
                ok = false;
                Console.WriteLine($"NG ExtHeader {name} dataLength={dataLength} typeCode={typeCode}: len={len} (expected {expectedLen})");
            }
            // scratch must stay within the 6-byte contract window
            if (actual[6..].IndexOfAnyExcept((byte)0xAA) >= 0)
            {
                ok = false;
                Console.WriteLine($"NG ExtHeader {name} dataLength={dataLength}: wrote beyond 6-byte window");
            }
        }
    }

    // ---- timestamp ----

    // known-answer vectors pin down the cascade reference (MessagePack-CSharp compatible)
    var tsKnown = new (DateTime Value, byte[] Expected)[]
    {
        (DateTime.UnixEpoch, [0xd6, 0xff, 0x00, 0x00, 0x00, 0x00]),
        (DateTime.UnixEpoch.AddSeconds(1), [0xd6, 0xff, 0x00, 0x00, 0x00, 0x01]),
        // 1 tick = 100ns: data64 = 100 << 34 = 0x00000190_00000000
        (DateTime.UnixEpoch.AddTicks(1), [0xd7, 0xff, 0x00, 0x00, 0x01, 0x90, 0x00, 0x00, 0x00, 0x00]),
        (DateTime.UnixEpoch.AddSeconds(-1), [0xc7, 0x0c, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff]),
        (DateTime.UnixEpoch.AddSeconds(4294967295), [0xd6, 0xff, 0xff, 0xff, 0xff, 0xff]),
        (DateTime.UnixEpoch.AddSeconds(4294967296), [0xd7, 0xff, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00]),
        (DateTime.UnixEpoch.AddSeconds((1L << 34) - 1), [0xd7, 0xff, 0x00, 0x00, 0x00, 0x03, 0xff, 0xff, 0xff, 0xff]),
        (DateTime.UnixEpoch.AddSeconds(1L << 34), [0xc7, 0x0c, 0xff, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00]),
    };
    foreach (var (value, expected) in tsKnown)
    {
        reference.Clear();
        var w = TimestampWriteBenchmark.WriteTimestampCascade(ref reference[0], value);
        if (w != expected.Length || !reference[..w].SequenceEqual(expected))
        {
            ok = false;
            Console.WriteLine($"NG Timestamp known-answer value={value:O}: got [{string.Join(",", reference[..w].ToArray().Select(x => $"{x:x2}"))}] expected [{string.Join(",", expected.Select(x => $"{x:x2}"))}]");
        }
    }

    var tsCandidates = new (string Name, WriteTimestampDelegate Fn)[]
    {
        ("Hybrid96", TimestampWriteBenchmark.WriteTimestampHybrid96),
        ("Branchless", TimestampWriteBenchmark.WriteTimestampBranchless),
        ("Library", (ref byte d, DateTime v) => MessagePack.MessagePackPrimitives.UnsafeWriteTimestamp(ref d, v)),
    };

    // format-boundary seconds (each ± neighbors) x tick fractions, plus range extremes and random
    var testTimes = new List<DateTime>();
    long[] boundarySeconds = [0, 1, 4294967295L, 4294967296L, (1L << 34) - 1, 1L << 34, -1, -62135596800L];
    int[] fractions = [0, 1, 9_999_999];
    foreach (var s in boundarySeconds)
    {
        foreach (var d in (long[])[-1, 0, 1])
        {
            foreach (var frac in fractions)
            {
                long ticks = (62135596800L + s + d) * TimeSpan.TicksPerSecond + frac;
                if (ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks)
                {
                    testTimes.Add(new DateTime(ticks, DateTimeKind.Utc));
                    testTimes.Add(new DateTime(ticks, DateTimeKind.Unspecified));
                }
            }
        }
    }
    testTimes.Add(DateTime.MinValue);
    testTimes.Add(DateTime.MaxValue);
    for (int i = 0; i < 100_000; i++)
    {
        testTimes.Add(new DateTime(rand.NextInt64(0, DateTime.MaxValue.Ticks + 1), rand.Next(2) == 0 ? DateTimeKind.Utc : DateTimeKind.Unspecified));
    }
    // Kind.Local goes through the same ToUniversalTime in every candidate; a few mid-range
    // values confirm the conversion path agrees (extremes skipped: clamping is tz-dependent)
    for (int i = 0; i < 100; i++)
    {
        testTimes.Add(new DateTime(DateTime.UnixEpoch.Ticks + rand.NextInt64(0, 2_000_000_000_000_000_000L), DateTimeKind.Local));
    }

    foreach (var value in testTimes)
    {
        reference.Fill(0xAA);
        var expectedLen = TimestampWriteBenchmark.WriteTimestampCascade(ref reference[0], value);
        foreach (var (name, fn) in tsCandidates)
        {
            actual.Fill(0xAA);
            var len = fn(ref actual[0], value);
            if (len != expectedLen || !actual[..len].SequenceEqual(reference[..expectedLen]))
            {
                ok = false;
                Console.WriteLine($"NG Timestamp {name} value={value:O} kind={value.Kind}: len={len} (expected {expectedLen})");
            }
            // scratch must stay within the 15-byte contract window
            if (actual[15..].IndexOfAnyExcept((byte)0xAA) >= 0)
            {
                ok = false;
                Console.WriteLine($"NG Timestamp {name} value={value:O}: wrote beyond 15-byte window");
            }
        }
    }
    return ok;
}

static bool VerifyHugeString()
{
    var ok = true;
    const int threshold = (int.MaxValue - 5) / 3; // MessagePackPrimitives.MaxWorstCaseStringLength

    try
    {
        // at the threshold the O(1) bound is still used and fits int exactly (3n+5 = int.MaxValue - 2)
        {
            var s = new string('x', threshold);
            var max = MessagePack.MessagePackPrimitives.GetMaxStringByteCount(s);
            if (max != threshold * 3 + 5)
            {
                ok = false;
                Console.WriteLine($"NG HugeString sizing at threshold: {max} (expected {threshold * 3 + 5})");
            }
        }

        // one past the threshold, ascii: exact sizing (n+5) + WriteHugeString path
        {
            int n = threshold + 1;
            var s = new string('x', n);
            var max = MessagePack.MessagePackPrimitives.GetMaxStringByteCount(s);
            if (max != n + 5)
            {
                ok = false;
                Console.WriteLine($"NG HugeString ascii sizing: {max} (expected {n + 5})");
            }
            var buffer = new byte[max];
            var written = MessagePack.MessagePackPrimitives.UnsafeWriteString(ref MemoryMarshal.GetArrayDataReference(buffer), s);
            if (written != max || buffer[0] != 0xdb
                || BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(1)) != (uint)n
                || buffer[5] != (byte)'x' || buffer[written - 1] != (byte)'x')
            {
                ok = false;
                Console.WriteLine($"NG HugeString ascii write: written={written} header=0x{buffer[0]:x2}");
            }
        }

        // one past the threshold, non-ascii at both ends: byteCount = (n-2) + 2*3 = n+4
        {
            int n = threshold + 1;
            var s = string.Create(n, 0, (span, _) => { span.Fill('x'); span[0] = 'あ'; span[^1] = 'あ'; });
            int byteCount = n + 4;
            var max = MessagePack.MessagePackPrimitives.GetMaxStringByteCount(s);
            if (max != byteCount + 5)
            {
                ok = false;
                Console.WriteLine($"NG HugeString mixed sizing: {max} (expected {byteCount + 5})");
            }
            var buffer = new byte[max];
            var written = MessagePack.MessagePackPrimitives.UnsafeWriteString(ref MemoryMarshal.GetArrayDataReference(buffer), s);
            ReadOnlySpan<byte> hiragana = [0xe3, 0x81, 0x82]; // 'あ'
            if (written != max || buffer[0] != 0xdb
                || BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(1)) != (uint)byteCount
                || !buffer.AsSpan(5, 3).SequenceEqual(hiragana) || buffer[8] != (byte)'x'
                || buffer[written - 4] != (byte)'x' || !buffer.AsSpan(written - 3, 3).SequenceEqual(hiragana))
            {
                ok = false;
                Console.WriteLine($"NG HugeString mixed write: written={written} header=0x{buffer[0]:x2}");
            }
        }
    }
    catch (OutOfMemoryException)
    {
        Console.WriteLine("SKIP HugeString: not enough memory (needs roughly 4GB free)");
    }
    return ok;
}

delegate bool TryWriteInt32Delegate(Span<byte> destination, int value, out int bytesWritten);
delegate bool TryReadInt32Delegate(ReadOnlySpan<byte> source, out int value, out int bytesConsumed);
delegate int WriteStringDelegate(ref byte destination, string value);
delegate int WriteByteDelegate(ref byte destination, byte value);
delegate int WriteUInt16Delegate(ref byte destination, ushort value);
delegate int WriteSByteDelegate(ref byte destination, sbyte value);
delegate int WriteInt16Delegate(ref byte destination, short value);
delegate int WriteExtHeaderDelegate(ref byte destination, sbyte typeCode, int dataLength);
delegate int WriteTimestampDelegate(ref byte destination, DateTime value);

// two-segment ReadOnlySequence builder for VerifyNbOfficial's segment-straddling checks
sealed class NbSequenceSegment : System.Buffers.ReadOnlySequenceSegment<byte>
{
    NbSequenceSegment(ReadOnlyMemory<byte> memory, NbSequenceSegment? next, long runningIndex)
    {
        Memory = memory;
        Next = next;
        RunningIndex = runningIndex;
    }

    public static ReadOnlySequence<byte> CreateSplit(byte[] data, int splitAt)
    {
        var second = new NbSequenceSegment(data.AsMemory(splitAt), null, splitAt);
        var first = new NbSequenceSegment(data.AsMemory(0, splitAt), second, 0);
        return new ReadOnlySequence<byte>(first, 0, second, data.Length - splitAt);
    }
}

public partial class Program { }
