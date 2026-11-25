extern alias V3;

// MAP-form twins of the RE:Dox corpus graphs (RedoxModels.cs): same class names, same members, same
// member order, in namespace RedoxMapData. The only difference is the msgpack contract: property-name
// keys instead of positions - [MessagePackObject(keyAsPropertyName: true)] for this repo's generator
// (and the v3 oracle), and no [Key] at all for Nerdbank.MessagePack, whose default contract is the
// property-name map. The key is the C# member name in every library (gsoc-2018's JsonPropertyName
// renames apply to the JSON side only). numbers.json binds a bare double[] and needs no twin (the
// witness still carries its shape, so every dataset resolves from one provider).
//
// Derived mechanically from RedoxModels.cs (scratch awk pass, not kept): drop every
// "[V3::MessagePack.Key(n), Nerdbank.MessagePack.Key(n)]" line, add keyAsPropertyName: true to every
// [V3::MessagePack.MessagePackObject], drop the IRedoxDataset marker. Regenerate the same way if
// RedoxModels.cs changes.

#pragma warning disable IDE1006 // naming matches the JSON documents

namespace RedoxMapData;

/// <summary>Nerdbank.MessagePack / PolyType shape witness for every map-form dataset root.</summary>
[PolyType.GenerateShapeFor<ApacheBuilds.Root>]
[PolyType.GenerateShapeFor<Canada.Root>]
[PolyType.GenerateShapeFor<CitmCatalog.Root>]
[PolyType.GenerateShapeFor<GitHubEvents.GitHubEvent[]>]
[PolyType.GenerateShapeFor<Dictionary<int, Gsoc2018.GsocProject>>]
[PolyType.GenerateShapeFor<Instruments.Root>]
[PolyType.GenerateShapeFor<MarineIk.Root>]
[PolyType.GenerateShapeFor<Mesh.Root>]
[PolyType.GenerateShapeFor<double[]>]
[PolyType.GenerateShapeFor<Random.Root>]
[PolyType.GenerateShapeFor<Twitter.Root>]
[PolyType.GenerateShapeFor<UpdateCenter.Root>]
public partial class RedoxMapWitness;

public sealed partial class ApacheBuilds
{
    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class Root
    {
        public AssignedLabel[]? assignedLabels { get; set; }

        public string? mode { get; set; }

        public string? nodeDescription { get; set; }

        public string? nodeName { get; set; }

        public int numExecutors { get; set; }

        public string? description { get; set; }

        public Job[]? jobs { get; set; }

        public LoadStatistics? overallLoad { get; set; }

        public View? primaryView { get; set; }

        public bool quietingDown { get; set; }

        public int slaveAgentPort { get; set; }

        public LoadStatistics? unlabeledLoad { get; set; }

        public bool useCrumbs { get; set; }

        public bool useSecurity { get; set; }

        public View[]? views { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Job
    {
        public string? name { get; set; }

        public string? url { get; set; }

        public string? color { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class View
    {
        public string? name { get; set; }

        public string? url { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class LoadStatistics
    {
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class AssignedLabel
    {
    }
}

public sealed partial class Canada
{
    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class Root
    {
        public string? type { get; set; }

        public Feature[]? features { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class Feature
    {
        public string? type { get; set; }

        public FeatureProperties? properties { get; set; }

        public Geometry? geometry { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class FeatureProperties
    {
        public string? name { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class Geometry
    {
        public string? type { get; set; }

        public double[][][]? coordinates { get; set; }
    }
}

public sealed partial class CitmCatalog
{
    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class Root
    {
        public Dictionary<int, string>? areaNames { get; set; }

        public Dictionary<int, string>? audienceSubCategoryNames { get; set; }

        public Dictionary<int, string>? blockNames { get; set; }

        public Dictionary<int, string>? seatCategoryNames { get; set; }

        public Dictionary<int, string>? subTopicNames { get; set; }

        public Dictionary<int, string>? subjectNames { get; set; }

        public Dictionary<int, string>? topicNames { get; set; }

        public Dictionary<int, int[]>? topicSubTopics { get; set; }

        public Dictionary<string, string>? venueNames { get; set; }

        public Dictionary<int, Event>? events { get; set; }

        public Performance[]? performances { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Event
    {
        public int id { get; set; }

        public string? name { get; set; }

        public string? description { get; set; }

        public string? subtitle { get; set; }

        public string? logo { get; set; }

        public int? subjectCode { get; set; }

        public int[]? topicIds { get; set; }

        public int[]? subTopicIds { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Performance
    {
        public int id { get; set; }

        public int eventId { get; set; }

        public string? name { get; set; }

        public string? description { get; set; }

        public string? logo { get; set; }

        public Price[]? prices { get; set; }

        public SeatCategory[]? seatCategories { get; set; }

        public long start { get; set; }

        public string? seatMapImage { get; set; }

        public string? venueCode { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Price
    {
        public int amount { get; set; }

        public int audienceSubCategoryId { get; set; }

        public int seatCategoryId { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class SeatCategory
    {
        public int seatCategoryId { get; set; }

        public Area[]? areas { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Area
    {
        public int areaId { get; set; }

        public int[]? blockIds { get; set; }
    }
}

public sealed partial class GitHubEvents
{
    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class GitHubEvent
    {
        public string? type { get; set; }

        public string? created_at { get; set; }

        public Actor? actor { get; set; }

        public RepoShort? repo { get; set; }

        public bool @public { get; set; }

        public Payload? payload { get; set; }

        public string? id { get; set; }

        public Actor? org { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Actor
    {
        public string? gravatar_id { get; set; }

        public string? login { get; set; }

        public string? avatar_url { get; set; }

        public string? url { get; set; }

        public long id { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class RepoShort
    {
        public string? url { get; set; }

        public long id { get; set; }

        public string? name { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Payload
    {
        public Commit[]? commits { get; set; }

        public int distinct_size { get; set; }

        public long push_id { get; set; }

        public string? head { get; set; }

        public string? before { get; set; }

        public int size { get; set; }

        public string? @ref { get; set; }

        public string? description { get; set; }

        public string? master_branch { get; set; }

        public string? ref_type { get; set; }

        public Repository? forkee { get; set; }

        public string? action { get; set; }

        public Issue? issue { get; set; }

        public Comment? comment { get; set; }

        public Page[]? pages { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Commit
    {
        public string? url { get; set; }

        public string? message { get; set; }

        public bool distinct { get; set; }

        public string? sha { get; set; }

        public Author2? author { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Author2
    {
        public string? email { get; set; }

        public string? name { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Repository
    {
        public string? description { get; set; }

        public bool fork { get; set; }

        public string? url { get; set; }

        public string? language { get; set; }

        public string? stargazers_url { get; set; }

        public string? clone_url { get; set; }

        public string? tags_url { get; set; }

        public string? full_name { get; set; }

        public string? merges_url { get; set; }

        public int forks { get; set; }

        public bool @private { get; set; }

        public string? git_refs_url { get; set; }

        public string? archive_url { get; set; }

        public string? collaborators_url { get; set; }

        public User3? owner { get; set; }

        public string? languages_url { get; set; }

        public string? trees_url { get; set; }

        public string? labels_url { get; set; }

        public string? html_url { get; set; }

        public string? pushed_at { get; set; }

        public string? created_at { get; set; }

        public bool has_issues { get; set; }

        public string? forks_url { get; set; }

        public string? branches_url { get; set; }

        public string? commits_url { get; set; }

        public string? notifications_url { get; set; }

        public int open_issues { get; set; }

        public string? contents_url { get; set; }

        public string? blobs_url { get; set; }

        public string? issues_url { get; set; }

        public string? compare_url { get; set; }

        public string? issue_events_url { get; set; }

        public string? name { get; set; }

        public string? updated_at { get; set; }

        public string? statuses_url { get; set; }

        public int forks_count { get; set; }

        public string? assignees_url { get; set; }

        public string? ssh_url { get; set; }

        public bool @public { get; set; }

        public bool has_wiki { get; set; }

        public string? subscribers_url { get; set; }

        public string? mirror_url { get; set; }

        public int watchers_count { get; set; }

        public long id { get; set; }

        public bool has_downloads { get; set; }

        public string? git_commits_url { get; set; }

        public string? downloads_url { get; set; }

        public string? pulls_url { get; set; }

        public string? homepage { get; set; }

        public string? issue_comment_url { get; set; }

        public string? hooks_url { get; set; }

        public string? subscription_url { get; set; }

        public string? milestones_url { get; set; }

        public string? svn_url { get; set; }

        public string? events_url { get; set; }

        public string? git_tags_url { get; set; }

        public string? teams_url { get; set; }

        public string? comments_url { get; set; }

        public int open_issues_count { get; set; }

        public string? keys_url { get; set; }

        public string? git_url { get; set; }

        public string? contributors_url { get; set; }

        public int size { get; set; }

        public int watchers { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class User3
    {
        public string? url { get; set; }

        public string? gists_url { get; set; }

        public string? gravatar_id { get; set; }

        public string? type { get; set; }

        public string? avatar_url { get; set; }

        public string? subscriptions_url { get; set; }

        public string? organizations_url { get; set; }

        public string? received_events_url { get; set; }

        public string? repos_url { get; set; }

        public string? login { get; set; }

        public long id { get; set; }

        public string? starred_url { get; set; }

        public string? events_url { get; set; }

        public string? followers_url { get; set; }

        public string? following_url { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Issue
    {
        public User3? user { get; set; }

        public string? url { get; set; }

        public object[]? labels { get; set; }

        public string? html_url { get; set; }

        public string? labels_url { get; set; }

        public PullRequest? pull_request { get; set; }

        public string? created_at { get; set; }

        public string? closed_at { get; set; }

        public object? milestone { get; set; }

        public string? title { get; set; }

        public string? body { get; set; }

        public string? updated_at { get; set; }

        public int number { get; set; }

        public string? state { get; set; }

        public User3? assignee { get; set; }

        public long id { get; set; }

        public string? events_url { get; set; }

        public string? comments_url { get; set; }

        public int comments { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class PullRequest
    {
        public string? html_url { get; set; }

        public string? patch_url { get; set; }

        public string? diff_url { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Comment
    {
        public User3? user { get; set; }

        public string? url { get; set; }

        public string? issue_url { get; set; }

        public string? created_at { get; set; }

        public string? body { get; set; }

        public string? updated_at { get; set; }

        public long id { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Page
    {
        public string? page_name { get; set; }

        public string? html_url { get; set; }

        public string? title { get; set; }

        public string? sha { get; set; }

        public string? summary { get; set; }

        public string? action { get; set; }
    }
}

public sealed partial class Gsoc2018
{
    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class GsocProject
    {
        [System.Text.Json.Serialization.JsonPropertyName("@context")]
        public string? Context { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("@type")]
        public string? Type { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string? Name { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("description")]
        public string? Description { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("sponsor")]
        public Sponsor? Sponsor { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("author")]
        public Author? Author { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Sponsor
    {
        [System.Text.Json.Serialization.JsonPropertyName("@type")]
        public string? Type { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string? Name { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("disambiguatingDescription")]
        public string? DisambiguatingDescription { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("description")]
        public string? Description { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("url")]
        public string? Url { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("logo")]
        public string? Logo { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Author
    {
        [System.Text.Json.Serialization.JsonPropertyName("@type")]
        public string? Type { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string? Name { get; set; }
    }
}

public sealed partial class Instruments
{
    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Root
    {
        public object? graphstate { get; set; }

        public Instrument[]? instruments { get; set; }

        public string? message { get; set; }

        public string? name { get; set; }

        public object? orderlist { get; set; }

        public Pattern[]? patterns { get; set; }

        public object? pluginstate { get; set; }

        public Sample[]? samples { get; set; }

        public int version { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Instrument
    {
        public int default_filter_cutoff { get; set; }

        public bool default_filter_cutoff_enabled { get; set; }

        public int default_filter_mode { get; set; }

        public int default_filter_resonance { get; set; }

        public bool default_filter_resonance_enabled { get; set; }

        public int default_pan { get; set; }

        public int duplicate_check_type { get; set; }

        public int duplicate_note_action { get; set; }

        public int fadeout { get; set; }

        public int global_volume { get; set; }

        public int graph_insert { get; set; }

        public string? legacy_filename { get; set; }

        public int midi_bank { get; set; }

        public int midi_channel { get; set; }

        public int midi_drum_set { get; set; }

        public int midi_program { get; set; }

        public string? name { get; set; }

        public int new_note_action { get; set; }

        public object? note_map { get; set; }

        public Envelope? panning_envelope { get; set; }

        public Envelope? pitch_envelope { get; set; }

        public int pitch_pan_center { get; set; }

        public int pitch_pan_separation { get; set; }

        public int pitch_to_tempo_lock { get; set; }

        public int random_cutoff_weight { get; set; }

        public int random_pan_weight { get; set; }

        public int random_resonance_weight { get; set; }

        public int random_volume_weight { get; set; }

        public object? sample_map { get; set; }

        public object? tuning { get; set; }

        public Envelope? volume_envelope { get; set; }

        public int volume_ramp_down { get; set; }

        public int volume_ramp_up { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Envelope
    {
        public int loop_end { get; set; }

        public int loop_start { get; set; }

        public EnvelopeNode[]? nodes { get; set; }

        public int release_node { get; set; }

        public int sustain_end { get; set; }

        public int sustain_start { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class EnvelopeNode
    {
        public int tick { get; set; }

        public int value { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Pattern
    {
        public PatternRow[]? data { get; set; }

        public string? name { get; set; }

        public int rows { get; set; }

        public int rows_per_beat { get; set; }

        public int rows_per_measure { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class PatternRow
    {
        public int channel { get; set; }

        public int fxcmd { get; set; }

        public int fxparam { get; set; }

        public int instr { get; set; }

        public int note { get; set; }

        public int row { get; set; }

        public int volcmd { get; set; }

        public int volval { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Sample
    {
        public int c5_samplerate { get; set; }

        public int global_volume { get; set; }

        public string? legacy_filename { get; set; }

        public int length { get; set; }

        public int loop_end { get; set; }

        public int loop_start { get; set; }

        public string? name { get; set; }

        public int pan { get; set; }

        public int sustain_end { get; set; }

        public int sustain_start { get; set; }

        public int vibrato_depth { get; set; }

        public int vibrato_rate { get; set; }

        public int vibrato_sweep { get; set; }

        public int vibrato_type { get; set; }

        public int volume { get; set; }
    }
}

public sealed partial class MarineIk
{
    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Root
    {
        public MarineImage[]? images { get; set; }

        public MarineGeometry[]? geometries { get; set; }

        public MarineTexture[]? textures { get; set; }

        public MarineMetadata? metadata { get; set; }

        public MarineMaterial[]? materials { get; set; }

        public MarineSceneObject? @object { get; set; }

        public MarineTopAnimation[]? animations { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineImage
    {
        public string? url { get; set; }

        public string? uuid { get; set; }

        public string? name { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineTexture
    {
        public int[]? repeat { get; set; }

        public int[]? wrap { get; set; }

        public int anisotropy { get; set; }

        public string? image { get; set; }

        public string? name { get; set; }

        public int mapping { get; set; }

        public int minFilter { get; set; }

        public string? uuid { get; set; }

        public int magFilter { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineMetadata
    {
        public string? sourceFile { get; set; }

        public string? generator { get; set; }

        public string? type { get; set; }

        public double version { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineMaterial
    {
        public int vertexColors { get; set; }

        public string? name { get; set; }

        public string? type { get; set; }

        public string? uuid { get; set; }

        public string? blending { get; set; }

        public string? map { get; set; }

        public bool transparent { get; set; }

        public bool depthTest { get; set; }

        public int color { get; set; }

        public int shininess { get; set; }

        public int emissive { get; set; }

        public bool depthWrite { get; set; }

        public int specular { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineGeometry
    {
        public string? type { get; set; }

        public string? uuid { get; set; }

        public MarineGeometryData? data { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineGeometryData
    {
        public double[][]? uvs { get; set; }

        public MarineLegacyAnimationClip[]? animations { get; set; }

        public double[]? vertices { get; set; }

        public MarineGeometryDataMetadata? metadata { get; set; }

        public string? name { get; set; }

        public double[]? skinWeights { get; set; }

        public int[]? skinIndices { get; set; }

        public int influencesPerVertex { get; set; }

        public double[]? normals { get; set; }

        public MarineBone[]? bones { get; set; }

        public int[]? faces { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineGeometryDataMetadata
    {
        public int uvs { get; set; }

        public int version { get; set; }

        public int faces { get; set; }

        public string? generator { get; set; }

        public int normals { get; set; }

        public int bones { get; set; }

        public int vertices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineBone
    {
        public int parent { get; set; }

        public double[]? pos { get; set; }

        public double[]? rotq { get; set; }

        public double[]? scl { get; set; }

        public string? name { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineLegacyAnimationClip
    {
        public MarineLegacyHierarchyNode[]? hierarchy { get; set; }

        public double length { get; set; }

        public int fps { get; set; }

        public string? name { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineLegacyHierarchyNode
    {
        public int parent { get; set; }

        public MarineLegacyKeyframe[]? keys { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineLegacyKeyframe
    {
        public double[]? pos { get; set; }

        public double time { get; set; }

        public double[]? scl { get; set; }

        public double[]? rot { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineSceneObject
    {
        public MarineSceneChild[]? children { get; set; }

        public string? type { get; set; }

        public double[]? matrix { get; set; }

        public string? uuid { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineSceneChild
    {
        public string? name { get; set; }

        public string? uuid { get; set; }

        public double[]? matrix { get; set; }

        public bool visible { get; set; }

        public string? type { get; set; }

        public string? material { get; set; }

        public bool castShadow { get; set; }

        public bool receiveShadow { get; set; }

        public string? geometry { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class MarineTopAnimation
    {
        public int fps { get; set; }

        public string? name { get; set; }
    }
}

public sealed partial class Mesh
{
    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class Root
    {
        public MeshBatch[]? batches { get; set; }

        public Dictionary<string, object>? morphTargets { get; set; }

        public double[]? positions { get; set; }

        public double[]? tex0 { get; set; }

        public uint[]? colors { get; set; }

        public double[][]? influences { get; set; }

        public double[]? normals { get; set; }

        public int[]? indices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class MeshBatch
    {
        public int[]? indexRange { get; set; }

        public int[]? vertexRange { get; set; }

        public int[]? usedBones { get; set; }
    }
}


public sealed partial class Random
{
    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class Root
    {
        public int id { get; set; }

        public string? jsonrpc { get; set; }

        public int total { get; set; }

        public User2[]? result { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class User2
    {
        public int id { get; set; }

        public string? avatar { get; set; }

        public int age { get; set; }

        public bool admin { get; set; }

        public string? name { get; set; }

        public string? company { get; set; }

        public string? phone { get; set; }

        public string? email { get; set; }

        public string? birthDate { get; set; }

        public Friend[]? friends { get; set; }

        public string? field { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class Friend
    {
        public int id { get; set; }

        public string? name { get; set; }

        public string? phone { get; set; }
    }
}

public sealed partial class Twitter
{
    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public sealed partial class Root
    {
        public Status[]? statuses { get; set; }

        public Search_Metadata? search_metadata { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Search_Metadata
    {
        public float completed_in { get; set; }

        public long max_id { get; set; }

        public string? max_id_str { get; set; }

        public string? next_results { get; set; }

        public string? query { get; set; }

        public string? refresh_url { get; set; }

        public int count { get; set; }

        public int since_id { get; set; }

        public string? since_id_str { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Status
    {
        public Metadata? metadata { get; set; }

        public string? created_at { get; set; }

        public long id { get; set; }

        public string? id_str { get; set; }

        public string? text { get; set; }

        public string? source { get; set; }

        public bool truncated { get; set; }

        public long? in_reply_to_status_id { get; set; }

        public string? in_reply_to_status_id_str { get; set; }

        public long? in_reply_to_user_id { get; set; }

        public string? in_reply_to_user_id_str { get; set; }

        public string? in_reply_to_screen_name { get; set; }

        public User? user { get; set; }

        public object? geo { get; set; }

        public object? coordinates { get; set; }

        public object? place { get; set; }

        public object? contributors { get; set; }

        public int retweet_count { get; set; }

        public int favorite_count { get; set; }

        public Entities1? entities { get; set; }

        public bool favorited { get; set; }

        public bool retweeted { get; set; }

        public string? lang { get; set; }

        public Retweeted_Status? retweeted_status { get; set; }

        public bool possibly_sensitive { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Metadata
    {
        public string? result_type { get; set; }

        public string? iso_language_code { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class User
    {
        public long id { get; set; }

        public string? id_str { get; set; }

        public string? name { get; set; }

        public string? screen_name { get; set; }

        public string? location { get; set; }

        public string? description { get; set; }

        public string? url { get; set; }

        public Entities? entities { get; set; }

        public bool @protected { get; set; }

        public int followers_count { get; set; }

        public int friends_count { get; set; }

        public int listed_count { get; set; }

        public string? created_at { get; set; }

        public int favourites_count { get; set; }

        public int? utc_offset { get; set; }

        public string? time_zone { get; set; }

        public bool geo_enabled { get; set; }

        public bool verified { get; set; }

        public int statuses_count { get; set; }

        public string? lang { get; set; }

        public bool contributors_enabled { get; set; }

        public bool is_translator { get; set; }

        public bool is_translation_enabled { get; set; }

        public string? profile_background_color { get; set; }

        public string? profile_background_image_url { get; set; }

        public string? profile_background_image_url_https { get; set; }

        public bool profile_background_tile { get; set; }

        public string? profile_image_url { get; set; }

        public string? profile_image_url_https { get; set; }

        public string? profile_banner_url { get; set; }

        public string? profile_link_color { get; set; }

        public string? profile_sidebar_border_color { get; set; }

        public string? profile_sidebar_fill_color { get; set; }

        public string? profile_text_color { get; set; }

        public bool profile_use_background_image { get; set; }

        public bool default_profile { get; set; }

        public bool default_profile_image { get; set; }

        public bool following { get; set; }

        public bool follow_request_sent { get; set; }

        public bool notifications { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Entities
    {
        public Description? description { get; set; }

        public Url1? url { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Description
    {
        public Url[]? urls { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Url
    {
        public string? url { get; set; }

        public string? expanded_url { get; set; }

        public string? display_url { get; set; }

        public int[]? indices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Url1
    {
        public Url2[]? urls { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Url2
    {
        public string? url { get; set; }

        public string? expanded_url { get; set; }

        public string? display_url { get; set; }

        public int[]? indices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Entities1
    {
        public Hashtag[]? hashtags { get; set; }

        public object[]? symbols { get; set; }

        public Url3[]? urls { get; set; }

        public User_Mentions[]? user_mentions { get; set; }

        public Medium[]? media { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Hashtag
    {
        public string? text { get; set; }

        public int[]? indices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Url3
    {
        public string? url { get; set; }

        public string? expanded_url { get; set; }

        public string? display_url { get; set; }

        public int[]? indices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class User_Mentions
    {
        public string? screen_name { get; set; }

        public string? name { get; set; }

        public long id { get; set; }

        public string? id_str { get; set; }

        public int[]? indices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Medium
    {
        public long id { get; set; }

        public string? id_str { get; set; }

        public int[]? indices { get; set; }

        public string? media_url { get; set; }

        public string? media_url_https { get; set; }

        public string? url { get; set; }

        public string? display_url { get; set; }

        public string? expanded_url { get; set; }

        public string? type { get; set; }

        public Sizes? sizes { get; set; }

        public long source_status_id { get; set; }

        public string? source_status_id_str { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Sizes
    {
        public Medium1? medium { get; set; }

        public Small? small { get; set; }

        public Thumb? thumb { get; set; }

        public Large? large { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Medium1
    {
        public int w { get; set; }

        public int h { get; set; }

        public string? resize { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Small
    {
        public int w { get; set; }

        public int h { get; set; }

        public string? resize { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Thumb
    {
        public int w { get; set; }

        public int h { get; set; }

        public string? resize { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Large
    {
        public int w { get; set; }

        public int h { get; set; }

        public string? resize { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Retweeted_Status
    {
        public Metadata1? metadata { get; set; }

        public string? created_at { get; set; }

        public long id { get; set; }

        public string? id_str { get; set; }

        public string? text { get; set; }

        public string? source { get; set; }

        public bool truncated { get; set; }

        public long? in_reply_to_status_id { get; set; }

        public string? in_reply_to_status_id_str { get; set; }

        public long? in_reply_to_user_id { get; set; }

        public string? in_reply_to_user_id_str { get; set; }

        public string? in_reply_to_screen_name { get; set; }

        public User1? user { get; set; }

        public object? geo { get; set; }

        public object? coordinates { get; set; }

        public object? place { get; set; }

        public object? contributors { get; set; }

        public int retweet_count { get; set; }

        public int favorite_count { get; set; }

        public Entities3? entities { get; set; }

        public bool favorited { get; set; }

        public bool retweeted { get; set; }

        public bool possibly_sensitive { get; set; }

        public string? lang { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Metadata1
    {
        public string? result_type { get; set; }

        public string? iso_language_code { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class User1
    {
        public long id { get; set; }

        public string? id_str { get; set; }

        public string? name { get; set; }

        public string? screen_name { get; set; }

        public string? location { get; set; }

        public string? description { get; set; }

        public string? url { get; set; }

        public Entities2? entities { get; set; }

        public bool @protected { get; set; }

        public int followers_count { get; set; }

        public int friends_count { get; set; }

        public int listed_count { get; set; }

        public string? created_at { get; set; }

        public int favourites_count { get; set; }

        public int? utc_offset { get; set; }

        public string? time_zone { get; set; }

        public bool geo_enabled { get; set; }

        public bool verified { get; set; }

        public int statuses_count { get; set; }

        public string? lang { get; set; }

        public bool contributors_enabled { get; set; }

        public bool is_translator { get; set; }

        public bool is_translation_enabled { get; set; }

        public string? profile_background_color { get; set; }

        public string? profile_background_image_url { get; set; }

        public string? profile_background_image_url_https { get; set; }

        public bool profile_background_tile { get; set; }

        public string? profile_image_url { get; set; }

        public string? profile_image_url_https { get; set; }

        public string? profile_banner_url { get; set; }

        public string? profile_link_color { get; set; }

        public string? profile_sidebar_border_color { get; set; }

        public string? profile_sidebar_fill_color { get; set; }

        public string? profile_text_color { get; set; }

        public bool profile_use_background_image { get; set; }

        public bool default_profile { get; set; }

        public bool default_profile_image { get; set; }

        public bool following { get; set; }

        public bool follow_request_sent { get; set; }

        public bool notifications { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Entities2
    {
        public Description1? description { get; set; }

        public Url5? url { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Description1
    {
        public Url4[]? urls { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Url4
    {
        public string? url { get; set; }

        public string? expanded_url { get; set; }

        public string? display_url { get; set; }

        public int[]? indices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Url5
    {
        public Url6[]? urls { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Url6
    {
        public string? url { get; set; }

        public string? expanded_url { get; set; }

        public string? display_url { get; set; }

        public int[]? indices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Entities3
    {
        public Hashtag1[]? hashtags { get; set; }

        public object[]? symbols { get; set; }

        public Url7[]? urls { get; set; }

        public User_Mentions1[]? user_mentions { get; set; }

        public Medium2[]? media { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Hashtag1
    {
        public string? text { get; set; }

        public int[]? indices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Url7
    {
        public string? url { get; set; }

        public string? expanded_url { get; set; }

        public string? display_url { get; set; }

        public int[]? indices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class User_Mentions1
    {
        public string? screen_name { get; set; }

        public string? name { get; set; }

        public long id { get; set; }

        public string? id_str { get; set; }

        public int[]? indices { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Medium2
    {
        public long id { get; set; }

        public string? id_str { get; set; }

        public int[]? indices { get; set; }

        public string? media_url { get; set; }

        public string? media_url_https { get; set; }

        public string? url { get; set; }

        public string? display_url { get; set; }

        public string? expanded_url { get; set; }

        public string? type { get; set; }

        public Sizes1? sizes { get; set; }

        public long source_status_id { get; set; }

        public string? source_status_id_str { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Sizes1
    {
        public Medium3? medium { get; set; }

        public Small1? small { get; set; }

        public Thumb1? thumb { get; set; }

        public Large1? large { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Medium3
    {
        public int w { get; set; }

        public int h { get; set; }

        public string? resize { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Small1
    {
        public int w { get; set; }

        public int h { get; set; }

        public string? resize { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Thumb1
    {
        public int w { get; set; }

        public int h { get; set; }

        public string? resize { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Large1
    {
        public int w { get; set; }

        public int h { get; set; }

        public string? resize { get; set; }
    }
}

public sealed partial class UpdateCenter
{
    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Root
    {
        public string? connectionCheckUrl { get; set; }

        public Core? core { get; set; }

        public string? id { get; set; }

        public Dictionary<string, Plugin>? plugins { get; set; }

        public Signature? signature { get; set; }

        public string? updateCenterVersion { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Core
    {
        public string? buildDate { get; set; }

        public string? name { get; set; }

        public string? sha1 { get; set; }

        public string? url { get; set; }

        public string? version { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Plugin
    {
        public string? buildDate { get; set; }

        public Dependency[]? dependencies { get; set; }

        public Developer[]? developers { get; set; }

        public string? excerpt { get; set; }

        public string? gav { get; set; }

        public string[]? labels { get; set; }

        public string? name { get; set; }

        public string? previousTimestamp { get; set; }

        public string? previousVersion { get; set; }

        public string? releaseTimestamp { get; set; }

        public string? requiredCore { get; set; }

        public string? scm { get; set; }

        public string? sha1 { get; set; }

        public string? title { get; set; }

        public string? url { get; set; }

        public string? version { get; set; }

        public string? wiki { get; set; }

        public string? compatibleSinceVersion { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Dependency
    {
        public string? name { get; set; }

        public bool optional { get; set; }

        public string? version { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Developer
    {
        public string? developerId { get; set; }

        public string? email { get; set; }

        public string? name { get; set; }
    }

    [V3::MessagePack.MessagePackObject(keyAsPropertyName: true)]
    public partial class Signature
    {
        public string[]? certificates { get; set; }

        public string? correct_digest { get; set; }

        public string? correct_signature { get; set; }

        public string? digest { get; set; }

        public string? signature { get; set; }
    }
}
