using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Gua.Reporting.Cloud;

namespace Gua.QA.Cli.Analysis;

internal static class AnalysisJob
{
    internal static readonly JsonSerializerOptions ResultJson = new(Settings.Json)
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    private static SceneSource Evidence(AnalysisSource source, Selection selection, Interval? range, string audio)
    {
        if (range is not {} r) return new(selection.Asset, null, [], audio, []);
        var frames = selection.Frames.Where(f => f.MediaUs >= r.StartUs && f.MediaUs < r.EndUs).ToArray();
        if (frames.Length == 0) throw new AnalysisException("invalidCoverage");
        var events = source.Observations;
        // Lower bound rather than scanning the entire action and state history for each scene.
        int lo = 0, hi = events.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (events[mid].MediaUs < r.StartUs) lo = mid + 1;
            else hi = mid;
        }
        int end = lo;
        while (end < events.Length && events[end].MediaUs < r.EndUs) end++;
        return new(selection.Asset, r, frames, audio, events[lo..end]);
    }

    internal static Scene[] Link(AnalysisSource target, AnalysisSource? baseline, Batch batch, Description[] descriptions,
        string? audio, string? comparisonAudio)
    {
        var frames = (batch.Target ?? batch.Baseline!).Frames;
        return descriptions.Select(d =>
        {
            Interval? range = batch.Range is {} r ? new(
                d.First == 0 ? r.StartUs : frames[d.First].MediaUs,
                d.Last + 1 == frames.Length ? r.EndUs : frames[d.Last + 1].MediaUs) : null;
            return new Scene(batch.Target == null ? null : Evidence(target, batch.Target, range, audio!),
                batch.Baseline == null ? null : Evidence(baseline!, batch.Baseline, range, comparisonAudio!),
                d.Observation, d.Motion, d.Sound, d.Inference, d.Difference);
        }).ToArray();
    }

    internal static string ResultPath(string state, Guid id)
    {
        var directory = Directory.CreateDirectory(Path.Combine(state, "analysis"));
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        return Path.Combine(directory.FullName, id.ToString("D") + ".json");
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Save(string state, AnalysisResult result, string? secret)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result, ResultJson);
        if (secret != null && bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(secret)) >= 0)
            throw new AnalysisException("unsafeResult");
        var path = ResultPath(state, result.AnalysisId);
        var stage = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        try
        {
            using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            File.Move(stage, path, true);
        }
        finally { File.Delete(stage); }
        return Digest(bytes);
    }

    internal static async Task<(AnalysisResult Result, string? Hash)> RunAsync(string state, string runId,
        string? compare, AnalysisOptions options, bool allow, string? key, CancellationToken token,
        HttpMessageHandler? handler = null, Action<AnalysisPlan>? preview = null)
    {
        var id = Guid.NewGuid();
        AnalysisPlan? plan = null;
        List<Scene> scenes = [];
        AnalysisResult Result(string status, string? reason) =>
            new(1, id, runId, compare, status, reason, plan, [.. scenes],
                plan == null ? null : Planner.Remaining(plan.Target, scenes.Select(s => s.Target).OfType<SceneSource>()),
                plan?.Baseline == null ? null : Planner.Remaining(plan.Baseline, scenes.Select(s => s.Baseline).OfType<SceneSource>()));

        AnalysisResult result;
        try
        {
            token.ThrowIfCancellationRequested();
            using var target = await AnalysisSource.OpenAsync(state, runId, options, token);
            using var baseline = compare == null ? null : await OpenComparisonAsync(state, compare, options, token);
            (var candidate, var batches) = Planner.Create(target, baseline, options);
            var metadata = JsonSerializer.Serialize(candidate, Settings.Json);
            bool Unsafe(string value) => ReviewedAnalysis.ContainsLikelySecret(value) ||
                key != null && value.Contains(key, StringComparison.Ordinal);
            if (Unsafe(metadata) || target.Observations.Any(e => Unsafe(e.Id)) ||
                baseline?.Observations.Any(e => Unsafe(e.Id)) == true)
                throw new AnalysisException("unsafeMetadata");
            plan = candidate;
            if (batches.Length == 0) throw new AnalysisException("noEligibleMedia");
            if (!allow) return (Result("notAnalyzed", null), null);
            preview?.Invoke(plan);
            if (key == null || key.Length is < 12 or > 512 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
                throw new AnalysisException("missingOrInvalidKey");

            using var provider = new OpenAiAnalysis(key, handler);
            Save(state, Result("running", null), key);
            foreach (var batch in batches)
            {
                token.ThrowIfCancellationRequested();
                var left = batch.Target == null ? null : await target.ReadAsync(batch.Target, batch.Range, token);
                var right = batch.Baseline == null ? null : await baseline!.ReadAsync(batch.Baseline, batch.Range, token);
                var descriptions = await provider.DescribeAsync(plan, batch, left, right, token);
                token.ThrowIfCancellationRequested();
                scenes.AddRange(Link(target, baseline, batch, descriptions, left?.AudioStatus, right?.AudioStatus));
                if (batch != batches[^1]) Save(state, Result("running", null), key);
            }
            result = Result("completed", null);
            if (result.Target!.Unanalyzed.Length > 0 || result.Baseline?.Unanalyzed.Length > 0 ||
                result.Target.UnanalyzedImages.Length > 0 || result.Baseline?.UnanalyzedImages.Length > 0 ||
                scenes.Any(s => s.Target?.Audio is "incomplete" or "failed" or "withheld" ||
                    s.Baseline?.Audio is "incomplete" or "failed" or "withheld"))
                result = result with { Status = "partial", Reason = "incompleteCoverage" };
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            result = Result("cancelled", "cancelled");
        }
        catch (Exception e)
        {
            // No raw decoder output, response bodies, paths or exception text cross this boundary.
            var reason = e switch
            {
                AnalysisException failure => failure.Message,
                OperationCanceledException => "timeout",
                HttpRequestException => "providerUnavailable",
                JsonException or KeyNotFoundException when plan != null => "invalidResponse",
                _ => "invalidOrMissingEvidence"
            };
            result = Result(scenes.Count == 0 ? "failed" : "partial", reason);
        }
        return (result, allow ? Save(state, result, key) : null);
    }

    private static async Task<AnalysisSource> OpenComparisonAsync(string state, string id, AnalysisOptions options,
        CancellationToken token)
    {
        try { return await AnalysisSource.OpenAsync(state, id, options, token); }
        catch (AnalysisException e) when (e.Message is "runMissing" or "mediaMissing" or "timelineMissing")
        { throw new AnalysisException("comparisonMissing"); }
    }
}
