using System.Text.Json;
using Gua.Reporting;

namespace Gua.QA.Cli;

internal static class VisualScenarioReport
{
    // The envelope omits optional null fields such as commitSha and baselineSha256.
    private static readonly JsonSerializerOptions EnvelopeJson = new(Settings.Json) { RespectRequiredConstructorParameters = false };

    internal static VisualCheckpoint[] Read(LocalReport report, VisualScenario scenario,
        IReadOnlyList<ArtifactReference> artifacts, List<ArtifactReference> baselines, IReadOnlyDictionary<string, BaselineSupply> supplies, bool single = false)
    {
        var results = new List<VisualCheckpoint>();
        bool stopped = false;
        foreach (var point in scenario.Checkpoints)
        {
            string prefix = $"visual/check-{point.Id}/";
            var files = single ? artifacts.ToArray() : artifacts.Where(a => a.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            var baseline = baselines.Find(a => a.Path == $"baseline/test-{point.Id}/env-{scenario.Environment}.png");
            string reason = "not_run";
            long? pixels = null;
            var comparison = files.Where(a => a.Kind == "comparison" && Path.GetFileName(a.Path) == "comparison.json").ToArray();
            if (!stopped && files.Length != 0)
            {
                if (files.Any(a => a.Path == prefix + "unreachable.txt")) reason = "unreachable";
                else if (files.Any(a => a.Path == prefix + "capture_failed.txt")) reason = "capture_failed";
                else if (comparison is [var entry])
                {
                    using var stream = report.OpenArtifact(entry.Path);
                    if (stream.Length > 65536) throw new InvalidDataException("Oversized comparison record.");
                    using var doc = JsonDocument.Parse(stream);
                    var record = doc.RootElement;
                    reason = record.GetProperty("reason").GetString() ?? "";
                    pixels = record.GetProperty("differentPixels").GetInt64();
                    if (record.GetProperty("name").GetString() != "test-" + point.Id ||
                        record.GetProperty("variant").GetString() != "env-" + scenario.Environment ||
                        (reason == "matched") != record.GetProperty("matched").GetBoolean())
                        throw new InvalidDataException($"Comparison does not match checkpoint {point.Id}.");
                    if (reason is not ("matched" or "baseline_missing" or "dimension_mismatch" or "pixel_difference")
                        || pixels < 0 || (baseline == null) != (reason == "baseline_missing")
                        || files.Count(a => a.Kind == "image" && Path.GetFileName(a.Path) == "actual.png") != 1)
                        throw new InvalidDataException($"Invalid comparison for {point.Id}.");
                }
                else reason = "capture_failed";
            }
            else if (stopped && files.Length > 0)
                throw new InvalidDataException($"Unexpected result after an incomplete step: {point.Id}.");
            stopped = reason is "not_run" or "unreachable" or "capture_failed";
            results.Add(new(point.Id, scenario.Environment, scenario.Width, scenario.Height,
                reason switch { "matched" => "passed", "not_run" => "skipped", _ => "failed" },
                reason, pixels, baseline?.Sha256, files, supplies[point.Id].Branch, supplies[point.Id].SourceCommitSha, supplies[point.Id].Failure));
        }
        return results.ToArray();
    }

    internal static string Approve(Settings settings, string profileId, VisualScenario scenario,
        string runId, string checkpoint, string digest)
    {
        Settings.CheckId(runId);
        var report = new LocalReport(Path.Combine(settings.StateDirectory, "runs"), runId);
        using var stream = report.OpenArtifact("envelope.json");
        var envelope = JsonSerializer.Deserialize<ReportEnvelope>(stream, EnvelopeJson);
        if (envelope?.RunId != runId || envelope.Environment?.ProfileId != profileId || envelope.TestType != "visual")
            throw new InvalidDataException("Run does not match the visual profile.");
        var point = scenario.Checkpoints.FirstOrDefault(p => p.Id == checkpoint);
        var result = envelope.VisualCheckpoints?.FirstOrDefault(p => p.Id == checkpoint);
        if (point == null || result == null || result.BaselineBranch != scenario.BaselineBranch || result.Environment != scenario.Environment ||
            result.Width != scenario.Width || result.Height != scenario.Height)
            throw new InvalidDataException("Checkpoint baseline key does not match the reviewed Run.");
        var actual = result.Artifacts.Where(a => a.Kind == "image" && a.RunId == runId &&
            a.Path.StartsWith($"visual/check-{checkpoint}/", StringComparison.Ordinal) &&
            Path.GetFileName(a.Path) == "actual.png").ToArray();
        if (actual is not [var image] || !envelope.Artifacts.Contains(image) ||
            !image.Sha256.Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected the reviewed actual image of this checkpoint.");
        using var input = report.OpenArtifact(image.Path);
        return new LocalBaselines(settings.StateDirectory, scenario.Baseline(point), settings.Cloud).Approve(input, digest);
    }
}
