using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Reporting;

namespace Gua.QA.Cli.Analysis;

internal sealed class AnalysisSource(SourcePlan plan, LocalReport report, ArtifactReference[] files,
    string[] imageKeys, Sample[] frames, Observation[] observations, Movie? movie) : IDisposable
{
    internal SourcePlan Plan => plan;
    internal string[] ImageKeys => imageKeys;
    internal Sample[] Frames => frames;
    internal Observation[] Observations => observations;
    public void Dispose() => movie?.Dispose();

    internal static async Task<AnalysisSource> OpenAsync(string state, string id, AnalysisOptions options,
        CancellationToken token)
    {
        Settings.CheckId(id);
        var runs = Path.Combine(state, "runs");
        // LocalReport also serves writers. Don't create phantom Runs on a failed lookup.
        var prepared = !File.Exists(Path.Combine(runs, id, "envelope.json"));
        if (prepared && !File.Exists(Path.Combine(runs, id, "artifacts.json"))) throw new AnalysisException("runMissing");
        var report = new LocalReport(runs, id);
        using var file = report.OpenArtifact(prepared ? "artifacts.json" : "envelope.json");
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token));
        var envelope = prepared ? null : await report.ReadEnvelopeAsync(token);
        List<string> warnings = [];
        PlaytestEvidence? evidence = null;
        PlaytestProgress? progress = null;
        if (prepared)
        {
            (evidence, progress) = await report.ReadPreparedPlaytestAsync(await ReadProgressAsync(report, token), token);
            warnings.Add("localHandoffOnly");
        }
        else if (envelope!.TestType == "playtest")
        {
            var snapshot = await report.ReadPlaytestSnapshotAsync(await ReadProgressAsync(report, token), token);
            evidence = snapshot.Evidence;
            progress = snapshot.Progress;
        }
        else if (envelope.TestType is not ("ui" or "visual")) throw new AnalysisException("unsupportedRun");

        var build = envelope?.Environment.BuildSha256 ?? evidence!.Identity.BuildSha256;
        Settings.Hash(build, 64);
        if (envelope?.CommitSha != null) Settings.Hash(envelope.CommitSha, 40);
        SourcePlan source = new(id, envelope?.TestType ?? "playtest", build, envelope?.CommitSha,
            prepared ? null : hash, evidence?.Identity, [], null, 0, "notApplicable", [], [], [], prepared ? hash : null);
        var artifacts = envelope?.Artifacts ?? evidence!.Artifacts;
        var images = artifacts.Where(a => a.Kind == "image").ToArray();
        var videos = artifacts.Where(a => a.Kind is "video" or PlaytestEvidence.VideoKind).ToArray();
        if (images.Length > 0 && options.Media != "video")
        {
            if (videos.Length > 0) warnings.Add("videoNotSelected");
            if (images.Length > 512) throw new AnalysisException("tooManyImages");
            List<MediaAsset> assets = [];
            List<string> keys = [];
            foreach (var image in images)
            {
                var bytes = await ReadImageAsync(report, image, token);
                var point = envelope!.VisualCheckpoints?.SingleOrDefault(p => p.Artifacts.Contains(image));
                var role = Path.GetFileName(image.Path) switch
                {
                    "actual.png" => "actual", "expected.png" => "expected", "diff.png" => "diff", _ => null
                };
                if (point != null) Settings.CheckId(point.Id);
                if (point?.Component is {} component)
                {
                    var expected = role switch
                    {
                        "actual" => point.Images?.Actual, "expected" => point.Images?.Expected,
                        "diff" => point.Images?.Diff, _ => null
                    };
                    if (expected != image || component.Failure != null || component.Crop is not {} crop ||
                        crop.Width != component.Target.Width || crop.Height != component.Target.Height ||
                        BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)) != crop.Width ||
                        BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)) != crop.Height)
                        throw new AnalysisException("invalidCrop");
                    crop.Validate(component.FrameWidth, component.FrameHeight);
                }
                else if (point == null && envelope.VisualCheckpoints?.Any(p => p.Component != null) == true)
                    throw new AnalysisException("invalidCrop");
                // Single-screen Visual output uses a new timestamped directory on every run.
                var key = point != null && role != null ? $"checkpoint:{point.Id}:{role}" :
                    envelope.TestType == "visual" && role != null && image.Path.StartsWith("comparison/visual-", StringComparison.Ordinal)
                        ? "visual:" + role : "path:" + image.Path;
                if (keys.Contains(key)) throw new AnalysisException("ambiguousImage");
                keys.Add(key);
                assets.Add(Asset(image) with { Checkpoint = point?.Id, Role = role });
            }
            return new(source with { Media = [.. assets], Warnings = [.. warnings] }, report, images, [.. keys], [], [], null);
        }

        if (videos.Length == 0 || options.Media == "images") throw new AnalysisException("mediaMissing");
        if (videos.Length != 1) throw new AnalysisException("ambiguousVideo");
        var timeline = evidence?.Timeline;
        var index = artifacts.SingleOrDefault(a => a.Kind == PlaytestEvidence.TimelineKind);
        if (source.TestType == "playtest" && timeline == null) throw new AnalysisException("timelineMissing");
        var movie = await Movie.OpenAsync(report, videos[0], timeline, token);
        try
        {
            var frames = movie.Frames;
            var gaps = new List<Interval>();
            if (timeline != null)
            {
                for (int i = 0; i < timeline.Frames.Count; i++)
                    if (timeline.Frames[i].GapBefore)
                    {
                        if (i > 0) gaps.Add(new(frames[i - 1].MediaUs, frames[i].MediaUs));
                        else warnings.Add("missingStart");
                    }
                if (frames.Any(f => f.RunUs == null)) warnings.Add("unknownRunClock");
                if (timeline.HasAudio.HasValue && timeline.HasAudio != movie.HasAudio)
                    warnings.Add("audioDeclarationMismatch");
            }
            else warnings.Add("noRunClock");
            if (images.Length > 0) warnings.Add("imagesNotSelected");
            var events = evidence == null ? [] : MapObservations(evidence, progress, frames, warnings);
            var ranges = Select(options, movie.DurationUs, events, gaps);
            if (ranges.Length == 0) warnings.Add("noSelectedFrames");
            if (gaps.Count != 0) warnings.Add("recordingGaps");
            var audio = !movie.HasAudio ? "absent" : !options.Audio ? "disabled" :
                timeline?.HasAudio == false ? "withheld" : "enabled";
            source = source with { Media = [Asset(videos[0])], Timeline = index == null ? null : Asset(index),
                Audio = audio, DurationUs = movie.DurationUs, Selected = ranges, Gaps = Interval.Merge(gaps),
                Warnings = [.. warnings] };
            return new(source, report, videos, [], frames, events, movie);
        }
        catch { movie.Dispose(); throw; }
    }

    private static MediaAsset Asset(ArtifactReference file) =>
        new(file.Kind, file.ArtifactId, file.Sha256.ToLowerInvariant(), file.Bytes);

    private static async Task<byte[]> ReadImageAsync(LocalReport report, ArtifactReference image, CancellationToken token)
    {
        var bytes = await report.ReadVerifiedAsync(image, ArtifactContent.MaxBytes("image"), token);
        ArtifactContent.Validate(report.RunId, "image", bytes);
        return bytes;
    }

    internal async Task<MediaInput> ReadAsync(Selection selection, Interval? range, CancellationToken token)
    {
        if (range == null)
            return new([await ReadImageAsync(report, files[selection.Asset], token)], null, plan.Audio);
        return await movie!.ReadAsync(selection.Frames, range.Value, plan.Audio, token);
    }

    private static async Task<JsonElement?> ReadProgressAsync(LocalReport report, CancellationToken token)
    {
        // Only Playtest's explicit projection. Never read Planner input, objectives or raw state as progress.
        const string name = "playtest-progress.json";
        if (!File.Exists(Path.Combine(report.DirectoryPath, name))) return null;
        using var file = report.OpenArtifact(name);
        if (file.Length > 256 * 1024) throw new InvalidDataException();
        using var doc = await JsonDocument.ParseAsync(file, new JsonDocumentOptions { AllowDuplicateProperties = false }, token);
        var value = doc.RootElement;
        if (value.TryGetProperty("details", out var details)) value = details;
        if (value.TryGetProperty("playtestProgress", out var progress)) value = progress;
        return value.ValueKind == JsonValueKind.Null ? null : value.Clone();
    }

    internal static Interval[] Select(AnalysisOptions options, long duration, Observation[] events,
        IEnumerable<Interval> gaps)
    {
        if (options.Events.Length == 0) return Interval.Except([new(0, duration)], gaps);
        var windows = events.Where(e => options.Events.Contains(e.Kind)).Select(e =>
            new Interval(Math.Max(0, e.MediaUs - options.BeforeSeconds * 1_000_000L),
                Math.Min(duration, e.MediaUs + Math.Max(1, options.AfterSeconds * 1_000_000L))));
        return Interval.Except(windows, gaps);
    }

    private static Observation[] MapObservations(PlaytestEvidence evidence, PlaytestProgress? progress,
        Sample[] frames, List<string> warnings)
    {
        var timeline = evidence.Timeline!;
        List<Observation> mapped = [];
        var known = frames.Where(f => f.RunUs != null).ToArray();
        var clock = known.Select(f => f.RunUs!.Value).ToArray();
        bool unmapped = false;
        void Add(string kind, string id, long runUs, int? occurrence = null)
        {
            // Associate with the displayed frame only for an exact observation or a bounded
            // interval between consecutive measured clocks. Never interpolate a missing clock.
            int i = Array.BinarySearch(clock, runUs);
            if (i < 0)
            {
                i = ~i - 1;
                if (i < 0 || i + 1 == known.Length || known[i + 1].Number != known[i].Number + 1 ||
                    timeline.Frames[known[i + 1].Number].GapBefore) { unmapped = true; return; }
            }
            else if (i > 0 && clock[i - 1] == runUs || i + 1 < known.Length && clock[i + 1] == runUs)
            { unmapped = true; return; }
            mapped.Add(new(kind, id, runUs, known[i].MediaUs, occurrence));
        }

        if (evidence.Actions == null) warnings.Add("actionsMissing");
        else foreach (var action in evidence.Actions.Entries)
            Add(action.Kind == "action" ? "input" : "event", action.Id, action.RunUs);
        if (evidence.States == null) warnings.Add("statesMissing");
        else
        {
            PlaytestState? previous = null;
            foreach (var state in evidence.States.Entries)
            {
                bool changed = previous != null && (state.Values.Count != previous.Values.Count ||
                    state.Values.Any(p => !previous.Values.TryGetValue(p.Key, out var value) ||
                        !JsonElement.DeepEquals(p.Value, value)));
                Add(changed ? "state" : "snapshot", state.Id, state.RunUs);
                previous = state;
            }
        }
        if (progress == null) warnings.Add("checkpointsMissing");
        else foreach (var point in progress.Checkpoints)
        {
            if (point.HistoryOmitted || point.ReachCount > point.Reaches.Count)
            {
                if (!warnings.Contains("checkpointHistoryOmitted")) warnings.Add("checkpointHistoryOmitted");
            }
            for (int i = 0; i < point.Reaches.Count; i++) Add("checkpoint", point.Id, point.Reaches[i].RunUs, i + 1);
        }
        if (unmapped) warnings.Add("unmappedEvents");
        return [.. mapped.OrderBy(e => e.MediaUs)];
    }
}
