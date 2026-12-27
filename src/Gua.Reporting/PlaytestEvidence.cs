using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Gua.Reporting;

// The five Scenario/build fields are copied verbatim from Playtest's run.json.identity.
// BuildSha256 identifies the product verified by the Runner.
public sealed record PlaytestIdentity(string RunId, string ScenarioId, string DefinitionVersion, string ScenarioSha256,
    string BuildId, string EnvironmentSha256, string BuildSha256);

public sealed record PlaytestAsset(Guid ArtifactId, long Bytes, string Sha256)
{
    public static PlaytestAsset From(ArtifactReference artifact) =>
        new(artifact.ArtifactId ?? throw new InvalidDataException("Missing Playtest artifact ID."),
            artifact.Bytes, artifact.Sha256);
}

// Number is the zero-based presentation order. RunUs is an observed monotonic
// timestamp, never a position inferred from FPS, PTS, or an engine tick.
public sealed record PlaytestFrame(int Number, long Pts, long? RunUs, bool GapBefore = false);
public sealed record PlaytestTimeline(int SchemaVersion, Guid ArtifactId, PlaytestIdentity Identity, PlaytestAsset Video,
    int Width, int Height, int TimeBaseNumerator, int TimeBaseDenominator, IReadOnlyList<PlaytestFrame> Frames)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasAudio { get; init; }
}

// The frame displayed at a recorded Run time is known only for a measured instant or
// between adjacent measurements. Never seek across missing samples or past the last frame.
public sealed class PlaytestFrameIndex
{
    private readonly PlaytestFrame[] measured;
    private readonly long[] clock;

    public PlaytestFrameIndex(PlaytestTimeline timeline)
    {
        measured = timeline.Frames.Where(f => f.RunUs.HasValue).ToArray();
        clock = measured.Select(f => f.RunUs!.Value).ToArray();
    }

    public int? Find(long runUs)
    {
        int i = Array.BinarySearch(clock, runUs);
        if (i < 0)
        {
            i = ~i - 1;
            if (i < 0 || i + 1 == measured.Length || measured[i + 1].Number != measured[i].Number + 1 ||
                measured[i + 1].GapBefore) return null;
        }
        else if (i > 0 && clock[i - 1] == runUs || i + 1 < clock.Length && clock[i + 1] == runUs) return null;
        return measured[i].Number;
    }
}

public sealed record PlaytestAction(string Id, long RunUs, string Kind, string Name);
public sealed record PlaytestState(string Id, long RunUs, IReadOnlyDictionary<string, JsonElement> Values);
public sealed record PlaytestTrack<T>(int SchemaVersion, Guid ArtifactId, PlaytestIdentity Identity,
    IReadOnlyList<T> Entries, PlaytestAsset? Timeline = null);
public sealed record PlaytestSample<T>(long OffsetUs, T Entry);
public sealed record PlaytestFrameContext(PlaytestFrame Frame, IReadOnlyList<PlaytestSample<PlaytestAction>> Actions,
    IReadOnlyList<PlaytestSample<PlaytestState>> States);

public sealed record PlaytestEvidence(PlaytestIdentity Identity, IReadOnlyList<ArtifactReference> Artifacts,
    PlaytestTimeline? Timeline, PlaytestTrack<PlaytestAction>? Actions, PlaytestTrack<PlaytestState>? States)
{
    public const string VideoKind = "playtest-video";
    public const string TimelineKind = "playtest-timeline";
    public const string ActionsKind = "playtest-actions";
    public const string StatesKind = "playtest-states";

    public PlaytestFrameContext AtFrame(int number, long radiusUs)
    {
        if (Timeline == null || number < 0 || number >= Timeline.Frames.Count)
            throw new ArgumentOutOfRangeException(nameof(number));
        ArgumentOutOfRangeException.ThrowIfNegative(radiusUs);
        var frame = Timeline.Frames[number];
        if (frame.RunUs is not long time) return new(frame, [], []);
        PlaytestSample<T>[] Nearby<T>(PlaytestTrack<T>? track, Func<T, long> readTime) =>
            track?.Entries.Select(entry => new PlaytestSample<T>(readTime(entry) - time, entry))
                .Where(item => Math.Abs(item.OffsetUs) <= radiusUs).ToArray() ?? [];
        return new(frame, Nearby(Actions, a => a.RunUs), Nearby(States, s => s.RunUs));
    }
}

public sealed partial class LocalReport
{
    private const long MaxSafeInteger = 9_007_199_254_740_991;
    private static readonly JsonSerializerOptions EvidenceJson = new(Json)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict
    };
    private sealed record StoredIdentity(string ScenarioId, string DefinitionVersion, string ScenarioSha256,
        string BuildId, string EnvironmentSha256);
    private sealed record DocumentHeader(string RunId, StoredIdentity? Identity = null);
    private sealed record RunReference(string RunId);

    // Trust the saved envelope, not a subsequently replaced adapter manifest.
    public async Task<PlaytestEvidence?> ReadPlaytestEvidenceAsync(CancellationToken token = default) =>
        (await VerifyPlaytestAsync(await ReadEnvelopeAsync(token), token)).Evidence;

    private static bool PublicId(string? value) => value != null &&
        Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z");
    private static bool Digest(string? value) => value != null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");

    private async Task<PlaytestSnapshot> VerifyPlaytestAsync(ReportEnvelope envelope, CancellationToken token,
        bool readIdentity = false, JsonElement? progress = null)
    {
        if (envelope.TestType != "playtest" || envelope.RunId != RunId)
            throw new InvalidDataException("Expected a Playtest envelope for this Run.");
        if (progress is {} selected && envelope.PlaytestProgressSha256 is {} expected)
            await MatchPinnedProgressAsync(selected, expected, token);
        var result = await VerifyPlaytestFilesAsync(envelope.Artifacts, envelope.Environment.BuildSha256 ?? "",
            readIdentity, progress, token);
        return new(envelope, result.Identity, result.Evidence, result.Progress);
    }

    // A Playtest #99 handoff has the four documents and the recording, but no QA verdict or receipt yet.
    // Read it without creating an envelope, approving a transfer, or modifying the source directory.
    public async Task<(PlaytestEvidence Evidence, PlaytestProgress? Progress)> ReadPreparedPlaytestAsync(
        JsonElement? progress = null, CancellationToken token = default)
    {
        if (File.Exists(Path.Combine(DirectoryPath, "envelope.json")))
            throw new InvalidDataException("Use ReadPlaytestSnapshotAsync for a saved QA Run.");
        var result = await VerifyPlaytestFilesAsync(await ReadAdapterArtifactsAsync(token), null, true, progress, token);
        if (result.Evidence?.Timeline == null) throw new InvalidDataException("Expected a recording and timeline.");
        return (result.Evidence, result.Progress);
    }

    private async Task<(PlaytestIdentity? Identity, PlaytestEvidence? Evidence, PlaytestProgress? Progress)>
        VerifyPlaytestFilesAsync(IReadOnlyList<ArtifactReference> files, string? expectedBuild,
            bool readIdentity, JsonElement? progress, CancellationToken token)
    {
        if (files.Count is < 4 or > 8)
            throw new InvalidDataException("Expected four Playtest documents and up to four review artifacts.");
        var required = new[] { "run", "primary", "completion", "result" }
            .ToDictionary(name => "playtest-" + name, name => name + ".json", StringComparer.Ordinal);
        var assets = new Dictionary<string, ArtifactReference>(StringComparer.Ordinal);
        var ids = new HashSet<Guid>();
        foreach (var file in files)
        {
            if (file == null || string.IsNullOrEmpty(file.Kind) || file.RunId != RunId)
                throw new InvalidDataException("Invalid Playtest reference.");
            if (required.Remove(file.Kind, out var path))
            {
                if (file.Path != path || file.ArtifactId != null) throw new InvalidDataException("Unexpected Playtest document path.");
            }
            else if (file.Kind is not (PlaytestEvidence.VideoKind or PlaytestEvidence.TimelineKind or
                PlaytestEvidence.ActionsKind or PlaytestEvidence.StatesKind) ||
                file.ArtifactId is not Guid id || id == Guid.Empty || !ids.Add(id) || !assets.TryAdd(file.Kind, file) ||
                !Digest(file.Sha256) || file.Bytes is <= 0 or > MaxSafeInteger)
                throw new InvalidDataException("Unexpected or duplicate Playtest evidence.");
        }
        if (required.Count != 0 || assets.ContainsKey(PlaytestEvidence.VideoKind) != assets.ContainsKey(PlaytestEvidence.TimelineKind))
            throw new InvalidDataException("Incomplete Playtest manifest or missing video/timeline pair.");
        await VerifyArtifactsAsync(files, token);

        // Only the identity is needed. Interpretation of goals, events and verdicts stays in Playtest.
        StoredIdentity? stored = null;
        foreach (var file in files.Where(a => !assets.ContainsKey(a.Kind)))
        {
            using var input = OpenArtifact(file.Path);
            string? documentRun;
            if (file.Kind == "playtest-run" && (assets.Count > 0 || readIdentity))
            {
                var header = await JsonSerializer.DeserializeAsync<DocumentHeader>(input, Json, token);
                documentRun = header?.RunId;
                stored = header?.Identity;
            }
            else documentRun = (await JsonSerializer.DeserializeAsync<RunReference>(input, Json, token))?.RunId;
            if (documentRun != RunId) throw new InvalidDataException("Playtest document belongs to another Run.");
        }
        if (stored == null && assets.Count == 0 && !progress.HasValue) return (null, null, null);
        var index = assets.GetValueOrDefault(PlaytestEvidence.TimelineKind);
        var timeline = index == null ? null : await Read<PlaytestTimeline>(index);
        var buildHash = expectedBuild?.ToLowerInvariant() ?? timeline?.Identity.BuildSha256;
        if (stored == null || !PublicId(stored.ScenarioId) || !PublicId(stored.DefinitionVersion) || !PublicId(stored.BuildId) ||
            !Digest(stored.ScenarioSha256) || !Digest(stored.EnvironmentSha256) ||
            buildHash == null || !Digest(buildHash))
            throw new InvalidDataException("Invalid Playtest Scenario or build identity.");
        if (stored.BuildId.StartsWith("sha256-", StringComparison.Ordinal) && Digest(stored.BuildId[7..]) &&
            stored.BuildId[7..] != buildHash)
            throw new InvalidDataException("Pinned Playtest build does not match the report.");
        var identity = new PlaytestIdentity(RunId, stored.ScenarioId, stored.DefinitionVersion, stored.ScenarioSha256,
            stored.BuildId, stored.EnvironmentSha256, buildHash);

        var points = progress is {} value ? ParseProgress(value, identity) : null;
        if (assets.Count == 0) return (identity, null, points);

        async Task<T> Read<T>(ArtifactReference file)
        {
            var bytes = await ReadVerifiedAsync(file, 16 * 1024 * 1024, token);
            return JsonSerializer.Deserialize<T>(bytes, EvidenceJson) ?? throw new InvalidDataException("Missing Playtest document.");
        }

        PlaytestAsset? timelineRef = null;
        if (index != null && timeline != null)
        {
            timelineRef = PlaytestAsset.From(index);
            if (timeline.SchemaVersion != 1 || timeline.ArtifactId != index.ArtifactId || timeline.Identity != identity ||
                timeline.Video != PlaytestAsset.From(assets[PlaytestEvidence.VideoKind]) ||
                timeline.Width <= 0 || timeline.Height <= 0 || timeline.TimeBaseNumerator <= 0 ||
                timeline.TimeBaseDenominator <= 0 || timeline.Frames.Count == 0)
                throw new InvalidDataException("Timeline does not match this Run and recording.");
            long pts = -1, lastObserved = -1;
            for (int i = 0; i < timeline.Frames.Count; i++)
            {
                var frame = timeline.Frames[i];
                if (frame == null || frame.Number != i || frame.Pts <= pts || frame.Pts > MaxSafeInteger ||
                    frame.RunUs is < 0 or > MaxSafeInteger || frame.RunUs < lastObserved)
                    throw new InvalidDataException("Invalid presentation order or monotonic clock mapping.");
                pts = frame.Pts;
                lastObserved = frame.RunUs ?? lastObserved;
            }
            // Private histories may extend past the clip. Keep them for local analysis,
            // but never accept a sharing projection that promises a seek into a gap.
            if (points is { ApprovedForSharing: true, ReviewedForSecrets: true })
            {
                var mapping = new PlaytestFrameIndex(timeline);
                foreach (var reach in points.Checkpoints.SelectMany(p => p.Reaches))
                    if (reach.SyncKey != null && mapping.Find(reach.RunUs) == null)
                        throw new InvalidDataException("Checkpoint sync key has no measured frame interval.");
            }
        }

        async Task<PlaytestTrack<T>?> Track<T>(string kind, Func<T, (string Id, long Time, bool Valid)> check)
        {
            if (!assets.TryGetValue(kind, out var file)) return null;
            var track = await Read<PlaytestTrack<T>>(file);
            if (track.SchemaVersion != 1 || track.Identity != identity || track.ArtifactId != file.ArtifactId ||
                track.Timeline != timelineRef) throw new InvalidDataException("History belongs to another Run or timeline.");
            long previous = -1;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in track.Entries)
            {
                if (entry == null) throw new InvalidDataException("Missing Playtest observation.");
                var (id, time, valid) = check(entry);
                if (!PublicId(id) || !seen.Add(id) || time is < 0 or > MaxSafeInteger || time < previous || !valid)
                    throw new InvalidDataException("Invalid public Playtest observation.");
                previous = time;
            }
            return track;
        }
        var actions = await Track<PlaytestAction>(PlaytestEvidence.ActionsKind,
            a => (a.Id, a.RunUs, a.Kind is "action" or "event" && PublicId(a.Name)));
        var states = await Track<PlaytestState>(PlaytestEvidence.StatesKind,
            s => (s.Id, s.RunUs, s.Values.Count is > 0 and <= 128 &&
                s.Values.All(p => PublicId(p.Key) && PublicValue(p.Value))));
        return (identity, new(identity, assets.Values.ToArray(), timeline, actions, states), points);
    }

    private static bool PublicValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => true,
        JsonValueKind.Number => value.TryGetDouble(out var n) && Math.Abs(n) <= MaxSafeInteger,
        JsonValueKind.String => PublicId(value.GetString()),
        _ => false
    };
}
