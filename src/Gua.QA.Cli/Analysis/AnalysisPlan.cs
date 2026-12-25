using Gua.Reporting;

namespace Gua.QA.Cli.Analysis;

internal sealed record AnalysisOptions(string[] Events, int BeforeSeconds, int AfterSeconds, int Fps, bool Audio,
    string Media = "auto")
{
    public string Mode => Events.Length == 0 ? "full" : "events";
}

// Half-open intervals on the media clock, in microseconds from the first presentation timestamp.
internal readonly record struct Interval(long StartUs, long EndUs)
{
    internal static Interval[] Merge(IEnumerable<Interval> ranges)
    {
        List<Interval> merged = [];
        foreach (var range in ranges.Where(r => r.EndUs > r.StartUs).OrderBy(r => r.StartUs))
        {
            if (merged.Count == 0 || merged[^1].EndUs < range.StartUs) merged.Add(range);
            else if (merged[^1].EndUs < range.EndUs) merged[^1] = new(merged[^1].StartUs, range.EndUs);
        }
        return [.. merged];
    }

    internal static Interval[] Except(IEnumerable<Interval> ranges, IEnumerable<Interval> excluded)
    {
        var holes = Merge(excluded);
        List<Interval> result = [];
        int index = 0;
        foreach (var range in Merge(ranges))
        {
            long start = range.StartUs;
            while (index < holes.Length && holes[index].StartUs < range.EndUs)
            {
                var hole = holes[index];
                if (hole.StartUs > start) result.Add(new(start, hole.StartUs));
                start = Math.Max(start, hole.EndUs);
                if (start >= range.EndUs) break;
                index++;
            }
            if (start < range.EndUs) result.Add(new(start, range.EndUs));
        }
        return [.. result];
    }
}

internal sealed record MediaAsset(string Kind, Guid? ArtifactId, string Sha256, long Bytes,
    string? Checkpoint = null, string? Role = null);
internal sealed record SourcePlan(string RunId, string TestType, string BuildSha256, string? CommitSha,
    string? EnvelopeSha256, PlaytestIdentity? Identity, MediaAsset[] Media, MediaAsset? Timeline,
    long DurationUs, string Audio, Interval[] Selected, Interval[] Gaps, string[] Warnings,
    string? ManifestSha256 = null, int[]? ExcludedImages = null)
{
    public Interval[] Excluded => Interval.Except([new(0, DurationUs)], Selected);
}
internal sealed record Estimate(int Requests, int PairedRequests, int Images, decimal AudioSeconds, decimal ApproximateUsd);
internal sealed record AnalysisPlan(AnalysisOptions Options, SourcePlan Target, SourcePlan? Baseline,
    string Model, string Effort, Estimate Estimate);
internal sealed record Observation(string Kind, string Id, long RunUs, long MediaUs, int? Occurrence = null);
internal sealed record Sample(int Number, long Pts, long MediaUs, long? RunUs);
internal sealed record SceneSource(int Asset, Interval? Range, Sample[] Frames, string Audio, Observation[] References);
internal sealed record Scene(SceneSource? Target, SceneSource? Baseline,
    string Observation, string Motion, string Sound, string Inference, string Difference);
internal sealed record Coverage(Interval[] Unanalyzed, int[] UnanalyzedImages);
internal sealed record AnalysisResult(int SchemaVersion, Guid AnalysisId, string RunId, string? CompareRunId,
    string Status, string? Reason, AnalysisPlan? Plan, Scene[] Scenes, Coverage? Target, Coverage? Baseline);

// These types are private to the analysis process. Never serialize a job, a file path or provider input as a result.
internal sealed record Selection(int Asset, Sample[] Frames);
internal sealed record Batch(Interval? Range, Selection? Target, Selection? Baseline)
{
    internal bool Paired => Target != null && Baseline != null;
}
internal sealed record MediaInput(byte[][] Images, byte[]? Audio, string AudioStatus);
internal sealed record Description(int First, int Last, string Observation, string Motion, string Sound,
    string Inference, string Difference);

internal static class Planner
{
    internal const string Terra = "gpt-6.1-terra", Astra = "gpt-6.3-astra";
    internal const int OutputLimit = 4096;

    internal static (AnalysisPlan Plan, Batch[] Batches) Create(AnalysisSource target,
        AnalysisSource? baseline, AnalysisOptions options)
    {
        var a = target.Plan;
        var b = baseline?.Plan;
        bool video = a.DurationUs > 0;
        if (b != null && (a.RunId == b.RunId || a.TestType != b.TestType || video != (b.DurationUs > 0) ||
            a.Identity?.ScenarioId != b.Identity?.ScenarioId || a.Identity?.DefinitionVersion != b.Identity?.DefinitionVersion ||
            a.Identity?.ScenarioSha256 != b.Identity?.ScenarioSha256))
            throw new AnalysisException("incompatibleComparison");
        if (!video && options.Events.Length != 0) throw new AnalysisException("eventsRequireVideo");

        List<Batch> batches = [];
        if (!video)
        {
            // A passing Visual check can legitimately lack expected.png and diff.png.
            // Compare only like roles. Never substitute a baseline or diff for a missing actual image.
            if (baseline != null)
            {
                static SourcePlan Match(AnalysisSource source, AnalysisSource other)
                {
                    var keys = other.ImageKeys.ToHashSet(StringComparer.Ordinal);
                    var excluded = Enumerable.Range(0, source.ImageKeys.Length)
                        .Where(i => !keys.Contains(source.ImageKeys[i])).ToArray();
                    if (excluded.Length == source.ImageKeys.Length || excluded.Any(i =>
                        source.Plan.TestType != "visual" || source.Plan.Media[i].Role is not ("expected" or "diff")))
                        throw new AnalysisException("imageSetMismatch");
                    return source.Plan with { ExcludedImages = excluded };
                }
                a = Match(target, baseline);
                b = Match(baseline, target);
            }
            for (int i = 0; i < a.Media.Length; i++)
            {
                if (a.ExcludedImages?.Contains(i) == true) continue;
                batches.Add(new(null, new(i, []), baseline == null ? null :
                    new(Array.IndexOf(baseline.ImageKeys, target.ImageKeys[i]), [])));
            }
        }
        else
        {
            // Align by elapsed media time. Preserve a longer ending or a one-sided event as
            // an observation of that side alone. Never extend the other side's consent window.
            var other = b?.Selected ?? [];
            var leftOnly = Interval.Except(a.Selected, other);
            var rightOnly = Interval.Except(other, a.Selected);
            var paired = Interval.Except(a.Selected, leftOnly);
            if (b != null && paired.Length == 0) throw new AnalysisException("noComparisonOverlap");
            var ranges = paired.Select(r => (r, true, true))
                .Concat(leftOnly.Select(r => (r, true, false)))
                .Concat(rightOnly.Select(r => (r, false, true))).OrderBy(r => r.Item1.StartUs);
            int targetIndex = 0, baselineIndex = 0;
            long window = 30_000_000L / options.Fps;
            foreach (var (range, includeLeft, includeRight) in ranges)
            {
                for (long start = range.StartUs; start < range.EndUs; start += window)
                {
                    Interval part = new(start, Math.Min(range.EndUs, start + window));
                    var left = includeLeft ? SampleFrames(target.Frames, part, options.Fps, ref targetIndex) : null;
                    var right = includeRight ? SampleFrames(baseline!.Frames, part, options.Fps, ref baselineIndex) : null;
                    if (left?.Length == 0 || right?.Length == 0) continue;
                    batches.Add(new(part, left == null ? null : new(0, left), right == null ? null : new(0, right)));
                }
            }
        }
        var model = video || b != null ? Astra : Terra;
        int pairs = batches.Count(j => j.Paired);
        if (b != null && pairs == 0) throw new AnalysisException("noComparisonOverlap");
        int images = batches.Sum(j => video ? (j.Target?.Frames.Length ?? 0) + (j.Baseline?.Frames.Length ?? 0) : b == null ? 1 : 2);
        decimal audio = batches.Sum(j => j.Range is {} r ? (r.EndUs - r.StartUs) *
            ((a.Audio == "enabled" && j.Target != null ? 1 : 0) + (b?.Audio == "enabled" && j.Baseline != null ? 1 : 0))
            : 0L) / 1_000_000m;
        // Planning assumptions, not a billing guarantee. See docs for the token budget and price snapshot.
        decimal input = images * 1024m + audio * 20m + batches.Count * 1500m;
        decimal usd = (input * (model == Astra ? 8 : 1) + batches.Count * 1024m * (model == Astra ? 40 : 5)) / 1_000_000m;
        return (new(options, a, b, model, "low", new(batches.Count, pairs, images, audio, decimal.Round(usd, 5))), [.. batches]);
    }

    private static Sample[] SampleFrames(Sample[] frames, Interval range, int fps, ref int index)
    {
        List<Sample> samples = [];
        long lastBucket = -1;
        while (index < frames.Length && frames[index].MediaUs < range.EndUs)
        {
            var frame = frames[index++];
            if (frame.MediaUs < range.StartUs) continue;
            long bucket = (frame.MediaUs - range.StartUs) * fps / 1_000_000;
            if (bucket == lastBucket) continue;
            samples.Add(frame);
            lastBucket = bucket;
        }
        // Keep the final displayed frame even at sparse sampling densities.
        if (samples.Count > 0 && samples[^1] != frames[index - 1]) samples.Add(frames[index - 1]);
        return [.. samples];
    }

    internal static Coverage Remaining(SourcePlan plan, IEnumerable<SceneSource> sources)
    {
        if (plan.DurationUs == 0)
            return new([], [.. Enumerable.Range(0, plan.Media.Length).Except(sources.Select(s => s.Asset))]);
        return new(Interval.Except([new(0, plan.DurationUs)], sources.Select(s => s.Range!.Value)), []);
    }
}

internal sealed class AnalysisException(string code) : Exception(code);
