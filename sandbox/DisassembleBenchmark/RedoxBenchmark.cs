extern alias V3;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using PolyType;
using PolyType.Abstractions;
using RedoxData;

// The CAPCOM RE:Dox serializer benchmark (github.com/CAPCOM-TD-OSS/REDox) across wire contracts: its
// twelve simdjson-data documents and POCO graphs, serialized and deserialized whole, one row per
// library and contract per direction per dataset:
//   V4Array         this repo's source-generated formatters, positional [Key] contract (RedoxModels.cs)
//   V4Map           the same, [MessagePackObject(keyAsPropertyName: true)] twins (RedoxModels.Map.cs)
//   NerdbankArray   Nerdbank.MessagePack 1.4.82, PolyType source-generated shapes, [Key] contract
//   NerdbankMap     the same over the twins with no [Key]: its default property-name map contract,
//                   SerializeDefaultValues = Always pinned (also the library default; every row must
//                   emit every member, see AnswerMapBenchmark)
//   SystemTextJson  System.Text.Json, default options (reflection metadata, UTF-8 bytes in and out)
// on the same data: System.Text.Json loads each document once into the array graph and once into the
// map twin graph, and every row deserializes its own serialized payload (the JSON row its own minified
// output, not the original file, whose whitespace would be charged to it otherwise). numbers.json binds
// a bare double[]: it has no contract, so its Array and Map rows are the same measurement twice.
//
// Setup is the correctness gate, per dataset: the two graphs re-serialize to identical JSON (the twins
// hold the same data); V4 bytes == MessagePack-CSharp 3.1.8 bytes in both contracts (v3's dynamic
// resolvers as the wire oracle - an oracle only, v3 has no row here since round 2); and each row's
// deserialized graph re-serialized by V4 is byte-identical to the V4 payload of its contract
// (field-by-field equality via the oracle wire). Nerdbank's wire is allowed to differ (it is reported
// when it does).
//
// MEASURED round 1 (Ryzen AI 9 HX 470, .NET 11 rc1, ShortRun x 10 iterations, --no-disasm --join; µs/op.
// ARRAY contract only, with the v3 rows this file carried until round 2 - 16c09059 has that lineup;
// columns V4 | v3 dynamic | v3 source-gen | Nerdbank; allocations equal across libraries except where noted):
//                  ---------- Serialize ----------   --------- Deserialize ---------
//   apache_builds    20.6 |   42.0 |   46.6 |   33.6     72.7 |  101.5 |  107.6 |   90.1
//   canada          405.0 |  439.6 |  441.5 |  504.8     1904 |   2221 |   2296 |   2440
//   citm_catalog    118.1 |  304.6 |  223.2 |  259.5    186.4 |  316.3 |  323.7 |  396.7
//   github_events     8.6 |   18.8 |   26.0 |   15.7     27.1 |   33.3 |   42.4 |   35.6
//   gsoc-2018       631.4 |  870.3 |  976.4 |  822.2     1189 |   1304 |   1405 |   1341
//   instruments       8.0 |   48.6 |   27.2 |   41.6     22.8 |   45.4 |   42.4 |   66.5
//   marine_ik       475.2 |  818.5 |  790.8 |  752.4     1553 |   2364 |   2642 |   2970
//   mesh            105.6 |  112.0 |  110.7 |  110.7    186.6 |  251.8 |  266.6 |  425.8
//   numbers          30.4 |   31.6 |   32.4 |   30.6      2.5 |   33.7 |   33.4 |   34.4
//   random          220.9 |  371.3 |  398.6 |  345.4    358.0 |  533.2 |  587.1 |  495.3
//   twitter         125.5 |  269.8 |  289.7 |  266.4    271.9 |  321.8 |  401.0 |  370.8
//   update-center   218.9 |  383.3 |  454.8 |  347.5    448.2 |  588.9 |  692.7 |  626.5
//   geomean ratio    1.00 |   1.81 |   1.80 |   1.67     1.00 |   1.67 |   1.82 |   1.91
// V4 is fastest on all 24 cells. The spread is widest on object-heavy documents (instruments, twitter,
// citm_catalog, update-center: 2-6x serialize) and narrowest on the number-array documents (canada, mesh,
// numbers serialize: within 10%), where every library is bound by the same float64 stream; numbers
// deserialize (a bare double[]) is the weave formatter's 13x. Serialize allocations: V4 1,651 KB vs
// 2,316 KB (marine_ik) and 432 vs 595 KB (mesh) - the others grow an intermediate buffer past the final
// 1,690 KB / 442 KB payload, V4 sizes it from the walk. Nerdbank's wire matched the oracle byte-for-byte
// on 11 documents; apache_builds differs in content at equal length (its {} member classes).
//
// MEASURED round 2 (i7-13700KF, .NET 11.0.0, ShortRun x 10 iterations, --no-disasm --join; different
// machine from round 1, compare ratios). The lineup above; µs/op,
// columns V4 array | V4 map | Nerdbank array | Nerdbank map | System.Text.Json:
//                  -------------- Serialize --------------   ------------- Deserialize -------------
//   apache_builds    23.4 |  23.6 |  37.7 |  46.2 |  106.5     72.9 |  76.7 |  86.1 | 113.8 |  144.6
//   canada          319.4 | 325.4 | 414.4 | 412.6 |   8393     1757 |  1756 |  1982 |  1988 |  10993
//   citm_catalog     79.3 | 100.2 | 185.4 | 290.6 |  666.9    184.6 | 227.6 | 361.6 | 674.4 |   1519
//   github_events     9.2 |  11.5 |  16.5 |  22.1 |   37.7     24.7 |  29.5 |  35.8 |  59.1 |   78.8
//   gsoc-2018       578.2 | 620.9 | 755.5 | 848.7 |   2626    985.7 |  1014 |  1078 |  1366 |   3187
//   instruments       7.0 |  12.5 |  34.8 |  60.2 |  128.8     23.2 |  40.6 |  53.7 | 147.9 |  182.5
//   marine_ik       440.1 | 459.7 | 699.4 | 757.6 |   7376     1076 |  1100 |  1856 |  2815 |   9284
//   mesh             84.8 |  86.4 | 105.1 | 103.7 |   2071    184.3 | 186.0 | 324.8 | 330.3 |   2201
//   numbers           6.6 |   6.6 |   7.8 |   7.9 |  601.3      4.4 |   4.4 |  29.0 |  28.4 |  473.5
//   random          162.8 | 177.9 | 249.9 | 314.3 |  884.1    330.9 | 379.1 | 448.8 | 704.9 |   1493
//   twitter         102.6 | 135.1 | 195.6 | 286.2 |  586.2    235.3 | 307.2 | 339.3 | 563.5 |   1023
//   update-center   197.8 | 218.8 | 284.5 | 344.7 |  623.5    373.4 | 435.9 | 524.5 | 818.2 |   1047
//   geomean ratio    1.00 |  1.15 |  1.70 |  2.08 |  10.20     1.00 |  1.14 |  1.69 |  2.45 |   6.44
// (canada and gsoc-2018 are from a second run of those two datasets: the full run's gsoc-2018 V4 array
// serialize cell read 686.6 at 3.8% standard error, which put the map row ahead of it; the re-run did
// not reproduce that. Every other cell is under 2% standard error, except numbers deserialize V4 at 2.2% / 2.7%.)
// V4 array is fastest on all 24 cells, and V4 MAP is ahead of Nerdbank ARRAY on all 24 as well. The
// map tax tracks how much of the document is member names: V4 pays 0-7% on the number-array and
// long-string documents (canada, mesh, marine_ik, gsoc-2018, apache_builds) and 23-79% on the
// small-object ones (citm_catalog, twitter, instruments); Nerdbank's map over its own array is 1.2x
// serialize / 1.5x deserialize in geomean and peaks on the same documents (instruments 1.7x / 2.8x,
// citm_catalog 1.6x / 1.9x). System.Text.Json is 2-8x behind V4 array on the object documents
// (instruments serialize: 18x) and, on the float documents (canada, marine_ik, mesh, numbers), 17-92x
// on serialize and 6-109x on deserialize (double formatting and parsing, by the look of where it
// concentrates; not profiled).
// Payload bytes (V4 array | V4 map | JSON; Nerdbank's are the same lengths in both contracts):
//   apache_builds 70,743 | 84,082 | 94,833        canada 1,057,058 | 1,057,119 | 2,090,234
//   citm_catalog 113,364 | 344,167 | 505,710      github_events 40,271 | 52,107 | 59,052
//   gsoc-2018 2,843,530 | 2,985,098 | 3,088,920   instruments 9,357 | 84,565 | 108,318
//   marine_ik 1,690,549 | 1,854,442 | 1,834,185   mesh 442,330 | 442,433 | 642,697
//   numbers 90,012 | 90,012 | 150,121             random 269,030 | 380,054 | 688,430
//   twitter 221,308 | 407,428 | 580,248           update-center 356,376 | 500,382 | 579,833
// Nerdbank's map wire is byte-identical to V4's (and the oracle's) on all twelve documents.
// Allocations: serialize is the payload for every msgpack row except Nerdbank on marine_ik (2,316 /
// 2,476 KB vs V4's 1,651 / 1,811) and mesh (595 vs 432 KB), as in round 1; deserialize is the graph,
// identical across the four msgpack rows; System.Text.Json allocates 3-4x the graph on the float
// documents (canada 8,735 vs 2,620 KB) and the JSON payload plus a few percent on serialize.
//
// GC NOTE (2026-11-25, after Int32ElementCodec gained its 3-byte-token lane, see
// Int32MidLaneBenchmark): mesh and marine_ik allocate LOH arrays on every deserialize, and their rows
// are bound by the GC mode at least as much as by the serializer. Re-measured with the lane, same
// machine, 10 iterations, us/op, V4 array | V4 map | Nerdbank array | Nerdbank map | System.Text.Json:
//   mesh        serialize    54.4 |  55.0 | 103.8 | 103.4 |  2087   (round 2: 84.8 | 86.4 | 105.1 | 103.7 | 2071)
//   mesh        deserialize 505.8 | 526.7 | 318.1 | 332.3 |  2183   (round 2: 184.3 | 186.0 | 324.8 | 330.3 | 2201)
//   mesh        deserialize, [GcConcurrent(false)]: 137.0 | 134.9 | 380.8 | 385.1 | 2374
//   marine_ik   serialize   421.9 | 440.5 | 662.6 | 782.1 |  7329   deserialize 1050 | 1073 | 1816 | 2603 | 9172
// Under the default concurrent GC the mesh deserialize row reads 2.7x WORSE than round 2 although the
// decode got faster (the reading: its LOH allocations now wait on a background gen2 GC); with blocking
// GCs it reads 137 us, 2.8x ahead of Nerdbank. Hence round 3.
//
// MEASURED round 3 (i7-13700KF, .NET 11.0.0, ShortRun x 10 iterations, --no-disasm --join, CONCURRENT GC
// OFF, with the int32 mid lane; every cell at or under 1.5% standard error). µs/op,
// columns V4 array | V4 map | Nerdbank array | Nerdbank map | System.Text.Json:
//                  -------------- Serialize --------------   ------------- Deserialize -------------
//   apache_builds    24.4 |  26.2 |  38.1 |  47.9 |  105.9     72.2 |  75.9 |  90.4 | 114.9 |  146.2
//   canada          504.4 | 535.0 | 596.8 | 596.6 |   8716     1137 |  1139 |  1519 |  1502 |   9821
//   citm_catalog    103.4 | 179.5 | 212.6 | 385.2 |  791.5    183.1 | 227.9 | 344.4 | 682.7 |   1520
//   github_events     9.3 |  11.1 |  15.7 |  22.5 |   36.6     24.7 |  28.4 |  35.3 |  67.0 |   76.4
//   gsoc-2018       847.1 | 924.6 |  1010 |  1120 |   2880     1036 |  1066 |  1132 |  1428 |   3406
//   instruments       7.1 |  11.6 |  41.4 |  62.3 |  116.3     23.0 |  42.0 |  58.3 | 147.2 |  181.6
//   marine_ik       615.4 | 626.1 | 919.2 | 993.9 |   7454    822.7 | 868.5 |  1588 |  2450 |   9141
//   mesh            122.2 | 131.3 | 175.2 | 179.4 |   2114    136.3 | 137.4 | 376.5 | 379.5 |   2314
//   numbers          26.2 |  25.6 |  26.4 |  26.5 |  576.0      4.3 |   4.2 |  29.8 |  31.5 |  478.6
//   random          238.4 | 279.5 | 329.7 | 423.8 |   1015    331.6 | 381.7 | 459.5 | 706.8 |   1495
//   twitter         200.1 | 306.3 | 301.8 | 459.5 |  794.0    234.1 | 303.5 | 336.4 | 583.0 |   1008
//   update-center   296.1 | 348.0 | 391.9 | 487.0 |  743.7    402.4 | 460.7 | 550.5 | 830.1 |   1048
//   geomean ratio    1.00 |  1.21 |  1.59 |  1.99 |   7.34     1.00 |  1.14 |  1.81 |  2.66 |   6.94
// V4 array is fastest on 23 cells and inside a four-way tie on the 24th (numbers serialize). V4 map is
// ahead of Nerdbank array on 22 and level with it on numbers and twitter serialize (306.3 vs 301.8).
// WHAT THE GC SETTING MOVED, against round 2 (V4 array): the setting does not remove the collector from
// the table, it changes which rows pay for it and on which thread.
//   - Serialize rows that return 85 KB or more (an LOH byte[] per call) are dearer: numbers 6.6 -> 26.2,
//     twitter 102.6 -> 200.1, canada 319 -> 504, update-center 198 -> 296, gsoc-2018 578 -> 847, random
//     163 -> 238, marine_ik 440 -> 615, citm_catalog 79 -> 103, and mesh 54.4 (with the lane, concurrent)
//     -> 122.2. The three documents under 85 KB did not move (apache_builds, github_events, instruments:
//     within 5%). The reading: a background GC had been clearing that garbage off the measured thread,
//     and a blocking one stops it. The bill grows with the payload: V4 map's twitter (407 KB against the
//     array form's 221 KB) went 135 -> 306. numbers serialize is now the collector: four msgpack rows at
//     26 us for a row that read 6.6 us in round 2.
//   - Deserialize is steadier and, where the graph holds LOH arrays, cheaper: canada 1757 -> 1137,
//     marine_ik 1076 -> 823, mesh 184 -> 136 (the lane and the setting together). The rest stayed within
//     8% (gsoc-2018 +5%, update-center +8%).
// So the deserialize half now compares the msgpack rows on equal GC footing (they allocate the same
// graph), and the serialize half charges every library a GC rent by payload size on top of its own
// cost, which compresses the ratios (Nerdbank
// array 1.70 -> 1.59, System.Text.Json 10.2 -> 7.3). The rows keep returning a fresh byte[] all the same
// (neuecc, 2026-11-25): how a library arrives at that array - sizing it, growing it, copying it - is part
// of its serialize and belongs in the measurement, so writing into a reused buffer is not an option here.
//
// MEASURED round 4 (i7-13700KF, .NET 11.0.0, ShortRun x 10 iterations, --no-disasm --join, concurrent GC off;
// 2026-12-03, the numbers in ReadMe.v4.md; same packages as round 3; every cell at or under 1.1% standard error
// except canada deserialize, 1.0-2.1%). µs/op, columns V4 array | V4 map | Nerdbank array | Nerdbank map | System.Text.Json:
//                  -------------- Serialize --------------   ------------- Deserialize -------------
//   apache_builds   22.7 |  22.1 |  35.7 |  46.0 | 103.5     68.4 |  72.5 |  81.9 | 108.9 | 138.1
//   canada         487.8 | 500.8 | 546.8 | 564.6 |  8514     1115 |  1092 |  1540 |  1486 |  9768
//   citm_catalog   102.6 | 185.5 | 205.7 | 375.4 | 776.2    168.8 | 209.9 | 345.3 | 742.8 |  1456
//   github_events    8.5 |  10.5 |  14.9 |  21.4 |  36.1     22.7 |  25.4 |  35.6 |  56.8 |  74.2
//   gsoc-2018      777.5 | 872.6 | 950.6 |  1046 |  2813     1016 |  1042 |  1125 |  1394 |  3351
//   instruments      6.9 |  11.6 |  33.8 |  60.3 | 125.6     21.4 |  39.5 |  56.7 | 144.8 | 176.2
//   marine_ik      599.5 | 602.1 | 906.3 | 978.9 |  7345    791.7 | 869.1 |  1534 |  2068 |  8985
//   mesh           123.9 | 129.4 | 171.2 | 179.2 |  2075    135.2 | 132.7 | 365.3 | 365.2 |  2272
//   numbers         25.7 |  25.6 |  26.1 |  26.1 | 592.4      4.2 |   4.2 |  27.9 |  28.1 | 469.7
//   random         225.7 | 278.1 | 319.9 | 425.1 |  1030    335.8 | 363.6 | 437.4 | 686.4 |  1519
//   twitter        196.6 | 300.3 | 293.9 | 446.6 | 763.9    224.4 | 299.4 | 334.8 | 563.3 |  1039
//   update-center  293.5 | 349.0 | 388.4 | 488.7 | 741.7    394.7 | 445.3 | 533.7 | 835.6 |  1071
//   geomean ratio   1.00 |  1.21 |  1.57 |  2.01 |  7.58     1.00 |  1.14 |  1.83 |  2.63 |  7.10
// Round 3 reproduced: the geomeans are within 0.03 of it except System.Text.Json (7.34 -> 7.58 serialize, 6.94 -> 7.10
// deserialize), and 113 of the 120 cells within 9% (the widest: Nerdbank array's instruments serialize, 41.4 -> 33.8). Contract for contract V4 is ahead of Nerdbank on all 24 cells (numbers
// serialize by 2%, the four-way tie of round 3), and V4 map is ahead of Nerdbank array on 23 (twitter serialize:
// 300.3 vs 293.9). V4 map reads level with or ahead of V4 array on five cells where the contract carries no
// weight (apache_builds and numbers serialize, canada, mesh and numbers deserialize: within 3%).
//
// Data: sandbox/DisassembleBenchmark/redox-data/*.json (gitignored; fetch-redox-data.ps1 downloads the
// pinned simdjson-data revision RE:Dox uses), overridable with REDOX_DATA_DIR.
//
// Usage:
//   dotnet run -c Release -- --redox-check                                  (setup gate only, in-process)
//   dotnet run -c Release -- --filter *RedoxBenchmark* --no-disasm --join   (the table; --iterations=N widens ShortRun)
// Concurrent GC is off since round 3 (the GC NOTE and round 3 above say what that buys and costs).
[GcConcurrent(false)]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[GenericTypeArguments(typeof(ApacheBuilds), typeof(ApacheBuilds.Root), typeof(RedoxMapData.ApacheBuilds.Root))]
[GenericTypeArguments(typeof(Canada), typeof(Canada.Root), typeof(RedoxMapData.Canada.Root))]
[GenericTypeArguments(typeof(CitmCatalog), typeof(CitmCatalog.Root), typeof(RedoxMapData.CitmCatalog.Root))]
[GenericTypeArguments(typeof(GitHubEvents), typeof(GitHubEvents.GitHubEvent[]), typeof(RedoxMapData.GitHubEvents.GitHubEvent[]))]
[GenericTypeArguments(typeof(Gsoc2018), typeof(Dictionary<int, Gsoc2018.GsocProject>), typeof(Dictionary<int, RedoxMapData.Gsoc2018.GsocProject>))]
[GenericTypeArguments(typeof(Instruments), typeof(Instruments.Root), typeof(RedoxMapData.Instruments.Root))]
[GenericTypeArguments(typeof(MarineIk), typeof(MarineIk.Root), typeof(RedoxMapData.MarineIk.Root))]
[GenericTypeArguments(typeof(Mesh), typeof(Mesh.Root), typeof(RedoxMapData.Mesh.Root))]
[GenericTypeArguments(typeof(Numbers), typeof(double[]), typeof(double[]))]
[GenericTypeArguments(typeof(RedoxData.Random), typeof(RedoxData.Random.Root), typeof(RedoxMapData.Random.Root))]
[GenericTypeArguments(typeof(Twitter), typeof(Twitter.Root), typeof(RedoxMapData.Twitter.Root))]
[GenericTypeArguments(typeof(UpdateCenter), typeof(UpdateCenter.Root), typeof(RedoxMapData.UpdateCenter.Root))]
public class RedoxBenchmark<TDataset, TRoot, TRootMap>
    where TDataset : IRedoxDataset
{
    static readonly ITypeShapeProvider nbProvider = TypeShapeResolver.Resolve<double[], RedoxWitness>().Provider;
    static readonly ITypeShapeProvider nbMapProvider = TypeShapeResolver.Resolve<double[], RedoxMapData.RedoxMapWitness>().Provider;

    readonly Nerdbank.MessagePack.MessagePackSerializer nb = new();
    readonly Nerdbank.MessagePack.MessagePackSerializer nbMap = new() { SerializeDefaultValues = Nerdbank.MessagePack.SerializeDefaultValuesPolicy.Always };
    readonly ITypeShape<TRoot> nbShape = (ITypeShape<TRoot>)(nbProvider.GetTypeShape(typeof(TRoot))
        ?? throw new InvalidOperationException($"RedoxWitness has no shape for {typeof(TRoot)}"));
    readonly ITypeShape<TRootMap> nbMapShape = (ITypeShape<TRootMap>)(nbMapProvider.GetTypeShape(typeof(TRootMap))
        ?? throw new InvalidOperationException($"RedoxMapWitness has no shape for {typeof(TRootMap)}"));

    TRoot root = default!;
    TRootMap rootMap = default!;
    byte[] v4Payload = default!;
    byte[] v4MapPayload = default!;
    byte[] nbPayload = default!;
    byte[] nbMapPayload = default!;
    byte[] jsonPayload = default!;

    public string Dataset => TDataset.FileName;
    public int V4PayloadLength => v4Payload.Length;
    public int V4MapPayloadLength => v4MapPayload.Length;
    public int NerdbankPayloadLength => nbPayload.Length;
    public int NerdbankMapPayloadLength => nbMapPayload.Length;
    public int JsonPayloadLength => jsonPayload.Length;

    [GlobalSetup]
    public void Setup()
    {
        var json = File.ReadAllBytes(RedoxDataFiles.Locate(TDataset.FileName));
        root = JsonSerializer.Deserialize<TRoot>(json) ?? throw new InvalidOperationException($"{TDataset.FileName}: System.Text.Json produced null");
        rootMap = JsonSerializer.Deserialize<TRootMap>(json) ?? throw new InvalidOperationException($"{TDataset.FileName}: System.Text.Json produced null (map twin)");

        // the two graphs hold the same data: they re-serialize to the same JSON
        jsonPayload = JsonSerializer.SerializeToUtf8Bytes(root);
        if (!JsonSerializer.SerializeToUtf8Bytes(rootMap).AsSpan().SequenceEqual(jsonPayload)) throw new InvalidOperationException($"verify failed ({TDataset.FileName}): the map twin graph differs from the array graph");

        v4Payload = MessagePack.MessagePackSerializer.Serialize(root);
        var v3Payload = V3::MessagePack.MessagePackSerializer.Serialize(root);
        if (!v3Payload.AsSpan().SequenceEqual(v4Payload)) throw new InvalidOperationException($"verify failed ({TDataset.FileName}): V4 array bytes ({v4Payload.Length}) != MessagePack-CSharp oracle ({v3Payload.Length})");

        v4MapPayload = MessagePack.MessagePackSerializer.Serialize(rootMap);
        var v3MapPayload = V3::MessagePack.MessagePackSerializer.Serialize(rootMap);
        if (!v3MapPayload.AsSpan().SequenceEqual(v4MapPayload)) throw new InvalidOperationException($"verify failed ({TDataset.FileName}): V4 map bytes ({v4MapPayload.Length}) != MessagePack-CSharp oracle ({v3MapPayload.Length})");

        nbPayload = nb.Serialize(root, nbShape);
        if (!nbPayload.AsSpan().SequenceEqual(v4Payload)) Console.WriteLine($"// note ({TDataset.FileName}): Nerdbank array wire differs from the oracle ({nbPayload.Length} B vs {v4Payload.Length} B)");
        nbMapPayload = nbMap.Serialize(rootMap, nbMapShape);
        if (!nbMapPayload.AsSpan().SequenceEqual(v4MapPayload)) Console.WriteLine($"// note ({TDataset.FileName}): Nerdbank map wire differs from the oracle ({nbMapPayload.Length} B vs {v4MapPayload.Length} B)");

        VerifyRoundtrip(MessagePack.MessagePackSerializer.Deserialize<TRoot>(v4Payload), "V4 array");
        VerifyRoundtrip(nb.Deserialize(nbPayload, nbShape), "Nerdbank array");
        VerifyRoundtrip(JsonSerializer.Deserialize<TRoot>(jsonPayload), "System.Text.Json");
        VerifyMapRoundtrip(MessagePack.MessagePackSerializer.Deserialize<TRootMap>(v4MapPayload), "V4 map");
        VerifyMapRoundtrip(nbMap.Deserialize(nbMapPayload, nbMapShape), "Nerdbank map");
    }

    void VerifyRoundtrip(TRoot? back, string label)
    {
        if (back is null) throw new InvalidOperationException($"verify failed ({TDataset.FileName}): {label} deserialized null");
        // field-by-field equality via the oracle wire: the roundtripped graph must re-serialize to the same bytes
        if (!MessagePack.MessagePackSerializer.Serialize(back).AsSpan().SequenceEqual(v4Payload)) throw new InvalidOperationException($"verify failed ({TDataset.FileName}): {label} roundtrip");
    }

    void VerifyMapRoundtrip(TRootMap? back, string label)
    {
        if (back is null) throw new InvalidOperationException($"verify failed ({TDataset.FileName}): {label} deserialized null");
        if (!MessagePack.MessagePackSerializer.Serialize(back).AsSpan().SequenceEqual(v4MapPayload)) throw new InvalidOperationException($"verify failed ({TDataset.FileName}): {label} roundtrip");
    }

    [BenchmarkCategory("Serialize"), Benchmark(Baseline = true)]
    public byte[] SerializeV4Array() => MessagePack.MessagePackSerializer.Serialize(root);

    [BenchmarkCategory("Serialize"), Benchmark]
    public byte[] SerializeV4Map() => MessagePack.MessagePackSerializer.Serialize(rootMap);

    [BenchmarkCategory("Serialize"), Benchmark]
    public byte[] SerializeNerdbankArray() => nb.Serialize(root, nbShape);

    [BenchmarkCategory("Serialize"), Benchmark]
    public byte[] SerializeNerdbankMap() => nbMap.Serialize(rootMap, nbMapShape);

    [BenchmarkCategory("Serialize"), Benchmark]
    public byte[] SerializeSystemTextJson() => JsonSerializer.SerializeToUtf8Bytes(root);

    [BenchmarkCategory("Deserialize"), Benchmark(Baseline = true)]
    public TRoot DeserializeV4Array() => MessagePack.MessagePackSerializer.Deserialize<TRoot>(v4Payload)!;

    [BenchmarkCategory("Deserialize"), Benchmark]
    public TRootMap DeserializeV4Map() => MessagePack.MessagePackSerializer.Deserialize<TRootMap>(v4MapPayload)!;

    [BenchmarkCategory("Deserialize"), Benchmark]
    public TRoot DeserializeNerdbankArray() => nb.Deserialize(nbPayload, nbShape)!;

    [BenchmarkCategory("Deserialize"), Benchmark]
    public TRootMap DeserializeNerdbankMap() => nbMap.Deserialize(nbMapPayload, nbMapShape)!;

    [BenchmarkCategory("Deserialize"), Benchmark]
    public TRoot DeserializeSystemTextJson() => JsonSerializer.Deserialize<TRoot>(jsonPayload)!;
}

/// <summary>Finds the RE:Dox documents: REDOX_DATA_DIR, else a redox-data folder in this directory or any parent.</summary>
public static class RedoxDataFiles
{
    public static string Locate(string fileName)
    {
        if (Environment.GetEnvironmentVariable("REDOX_DATA_DIR") is { Length: > 0 } dir)
        {
            var explicitPath = Path.Combine(dir, fileName);
            if (File.Exists(explicitPath)) return explicitPath;
            throw new FileNotFoundException($"REDOX_DATA_DIR is set but {explicitPath} does not exist");
        }

        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            var candidate = Path.Combine(current.FullName, "redox-data", fileName);
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException($"{fileName} not found in any redox-data folder above {AppContext.BaseDirectory}; run sandbox/DisassembleBenchmark/fetch-redox-data.ps1 or set REDOX_DATA_DIR");
    }
}

/// <summary>--redox-check: runs every dataset's Setup gate in-process and prints the wire sizes.</summary>
public static class RedoxCheck
{
    public static bool RunAll()
    {
        Console.WriteLine($"   {"",-20} {"v4 array",11} {"v4 map",11} {"nb array",11} {"nb map",11} {"json",11}   (payload bytes)");
        var ok = true;
        ok &= Run(new RedoxBenchmark<ApacheBuilds, ApacheBuilds.Root, RedoxMapData.ApacheBuilds.Root>());
        ok &= Run(new RedoxBenchmark<Canada, Canada.Root, RedoxMapData.Canada.Root>());
        ok &= Run(new RedoxBenchmark<CitmCatalog, CitmCatalog.Root, RedoxMapData.CitmCatalog.Root>());
        ok &= Run(new RedoxBenchmark<GitHubEvents, GitHubEvents.GitHubEvent[], RedoxMapData.GitHubEvents.GitHubEvent[]>());
        ok &= Run(new RedoxBenchmark<Gsoc2018, Dictionary<int, Gsoc2018.GsocProject>, Dictionary<int, RedoxMapData.Gsoc2018.GsocProject>>());
        ok &= Run(new RedoxBenchmark<Instruments, Instruments.Root, RedoxMapData.Instruments.Root>());
        ok &= Run(new RedoxBenchmark<MarineIk, MarineIk.Root, RedoxMapData.MarineIk.Root>());
        ok &= Run(new RedoxBenchmark<Mesh, Mesh.Root, RedoxMapData.Mesh.Root>());
        ok &= Run(new RedoxBenchmark<Numbers, double[], double[]>());
        ok &= Run(new RedoxBenchmark<RedoxData.Random, RedoxData.Random.Root, RedoxMapData.Random.Root>());
        ok &= Run(new RedoxBenchmark<Twitter, Twitter.Root, RedoxMapData.Twitter.Root>());
        ok &= Run(new RedoxBenchmark<UpdateCenter, UpdateCenter.Root, RedoxMapData.UpdateCenter.Root>());
        return ok;
    }

    static bool Run<TDataset, TRoot, TRootMap>(RedoxBenchmark<TDataset, TRoot, TRootMap> b)
        where TDataset : IRedoxDataset
    {
        try
        {
            b.Setup();
            Console.WriteLine($"OK {b.Dataset,-20} {b.V4PayloadLength,11:N0} {b.V4MapPayloadLength,11:N0} {b.NerdbankPayloadLength,11:N0} {b.NerdbankMapPayloadLength,11:N0} {b.JsonPayloadLength,11:N0}");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"NG {b.Dataset,-20} {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
