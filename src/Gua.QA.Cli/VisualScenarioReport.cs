using System.Buffers.Binary;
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
        bool hasComponents = scenario.Checkpoints.Any(p => p.Target != null);
        if (hasComponents && artifacts.Any(a => a.Kind == "image" &&
            !scenario.Checkpoints.Any(p => a.Path.StartsWith($"visual/check-{p.Id}/", StringComparison.Ordinal))))
            throw new InvalidDataException("Unexpected image outside the planned checkpoints.");
        foreach (var point in scenario.Checkpoints)
        {
            var key = scenario.Baseline(point);
            string prefix = $"visual/check-{point.Id}/";
            var files = single ? artifacts.ToArray() : artifacts.Where(a => a.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            var baseline = baselines.Find(a => a.Path == $"baseline/test-{key.Name}/env-{scenario.Environment}.png");
            string reason = "not_run";
            long? pixels = null;
            VisualImages? images = null;
            var comparison = files.Where(a => a.Kind == "comparison" && Path.GetFileName(a.Path) == "comparison.json").ToArray();
            if (!stopped && files.Length != 0)
            {
                if (files.Any(a => a.Path == prefix + "unreachable.txt")) reason = "unreachable";
                else if (files.Any(a => a.Path == prefix + "capture_failed.txt")) reason = "capture_failed";
                else if (comparison is [var entry])
                {
                    using var stream = report.OpenArtifact(entry.Path);
                    if (stream.Length > 65536) throw new InvalidDataException("Oversized comparison record.");
                    using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
                    var record = doc.RootElement;
                    reason = record.GetProperty("reason").GetString() ?? "";
                    pixels = record.GetProperty("differentPixels").GetInt64();
                    if (record.GetProperty("name").GetString() != "test-" + key.Name ||
                        record.GetProperty("variant").GetString() != "env-" + scenario.Environment ||
                        (reason == "matched") != record.GetProperty("matched").GetBoolean())
                        throw new InvalidDataException($"Comparison does not match checkpoint {point.Id}.");
                    if (reason is not ("matched" or "baseline_missing" or "dimension_mismatch" or "pixel_difference")
                        || pixels < 0 || (baseline == null) != (reason == "baseline_missing")
                        || files.Count(a => a.Kind == "image" && Path.GetFileName(a.Path) == "actual.png") != 1)
                        throw new InvalidDataException($"Invalid comparison for {point.Id}.");
                    ArtifactReference? Image(string file) => files.Where(a =>
                        a.Kind == "image" && Path.GetFileName(a.Path) == file).Take(2).ToArray() switch
                    {
                        [] => null, [var found] => found,
                        _ => throw new InvalidDataException("Duplicate checkpoint image role.")
                    };
                    if (hasComponents) images = new(Image("actual.png")!, Image("expected.png") ?? baseline, Image("diff.png"));
                    if (point.Target != null && (record.GetProperty("width").GetInt32() != key.Width ||
                        record.GetProperty("height").GetInt32() != key.Height ||
                        pixels > (long)key.Width * key.Height ||
                        reason == "pixel_difference" && (pixels == 0 || images?.Diff == null) ||
                        reason == "matched" && pixels != 0))
                        throw new InvalidDataException("Inconsistent component comparison.");
                }
                else reason = "capture_failed";
            }
            else if (stopped && files.Length > 0)
                throw new InvalidDataException($"Unexpected result after an incomplete step: {point.Id}.");
            stopped = reason is "not_run" or "unreachable" or "capture_failed";
            var component = point.Target == null ? null :
                ReadComponent(report, scenario, point.Target, key, prefix, files, images, baseline);
            if (component?.Failure != null && reason != "capture_failed")
                throw new InvalidDataException("Unexpected component failure outside a failed capture.");
            results.Add(new(point.Id, scenario.Environment, key.Width, key.Height,
                reason switch { "matched" => "passed", "not_run" => "skipped", _ => "failed" },
                reason, pixels, baseline?.Sha256, files, supplies[point.Id].Branch, supplies[point.Id].SourceCommitSha, supplies[point.Id].Failure)
                { Component = component, Images = images });
        }
        return results.ToArray();
    }

    private static VisualComponent ReadComponent(LocalReport report, VisualScenario scenario, VisualTarget target,
        VisualBaseline key, string prefix, ArtifactReference[] files, VisualImages? images, ArtifactReference? baseline)
    {
        var records = files.Where(a => a.Kind == "comparison" && a.Path == prefix + "target.json").Take(2).ToArray();
        if (records.Length > 1) throw new InvalidDataException("Duplicate target record.");
        VisualCapture? capture = null;
        if (records is [var metadata])
        {
            using var input = report.OpenArtifact(metadata.Path);
            if (input.Length > 4096) throw new InvalidDataException("Oversized target record.");
            capture = JsonSerializer.Deserialize<VisualCapture>(input, Settings.Json);
            if (capture == null || capture.Id != target.Id || capture.State != target.State ||
                capture.FrameWidth != scenario.Width || capture.FrameHeight != scenario.Height ||
                capture.Failure is not (null or "target_missing" or "target_ambiguous" or "target_hidden" or
                    "target_out_of_bounds" or "target_state_mismatch" or "target_size_mismatch" or "target_unstable"))
                throw new InvalidDataException("Component capture does not match the plan.");
        }
        if (images == null)
        {
            if (files.Any(a => a.Kind == "image") || capture?.Crop != null)
                throw new InvalidDataException("Unexpected image after a component capture failure.");
        }
        else
        {
            if (capture?.Crop is not {} crop || capture.Failure != null ||
                crop.Width != target.Width || crop.Height != target.Height ||
                !string.Equals(images.Expected?.Sha256, baseline?.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Missing or inconsistent component crop or baseline.");
            crop.Validate(scenario.Width, scenario.Height);
            if (scenario.Viewport is {} viewport && (crop.X < viewport.X || crop.Y < viewport.Y ||
                crop.X + crop.Width > viewport.X + viewport.Width || crop.Y + crop.Height > viewport.Y + viewport.Height))
                throw new InvalidDataException("Component crop is outside the viewport.");
            foreach (var image in files.Where(a => a.Kind == "image"))
            {
                if (image != images.Actual && image != images.Expected && image != images.Diff)
                    throw new InvalidDataException("Unexpected component image.");
                using var input = report.OpenArtifact(image.Path);
                var header = new byte[24];
                input.ReadExactly(header);
                if (!header.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                    !header.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                    BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16)) != target.Width ||
                    BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20)) != target.Height)
                    throw new InvalidDataException("Image does not have the declared component dimensions.");
            }
        }
        return new(target, scenario.Width, scenario.Height, scenario.Environment, key.Name, capture?.Crop, capture?.Failure);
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
        var (key, image) = ReviewTarget(envelope, scenario, checkpoint);
        if (!image.Sha256.Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected the reviewed actual image of this checkpoint.");
        using var input = report.OpenArtifact(image.Path);
        return new LocalBaselines(settings.StateDirectory, key, settings.Cloud).Approve(input, digest);
    }

    internal static (VisualBaseline Key, ArtifactReference Image) ReviewTarget(ReportEnvelope envelope,
        VisualScenario scenario, string checkpoint)
    {
        var point = scenario.Checkpoints.FirstOrDefault(p => p.Id == checkpoint);
        if (point == null || envelope.VisualCheckpoints?.Where(p => p?.Id == checkpoint).Take(2).ToArray() is not [var result])
            throw new InvalidDataException("Unknown or duplicate Visual checkpoint.");
        var key = scenario.Baseline(point);
        if (result.BaselineBranch != scenario.BaselineBranch || result.Environment != scenario.Environment ||
            result.Width != key.Width || result.Height != key.Height ||
            result.Component?.Target != point.Target || result.Component is {} component &&
            (component.BaselineName != key.Name || component.Crop == null || component.Failure != null ||
                component.FrameWidth != scenario.Width || component.FrameHeight != scenario.Height))
            throw new InvalidDataException("Checkpoint baseline key does not match the reviewed Run.");
        var actual = result.Artifacts.Where(a => a is { Kind: "image", Path: not null } && a.RunId == envelope.RunId &&
            a.Path.StartsWith($"visual/check-{checkpoint}/", StringComparison.Ordinal) &&
            Path.GetFileName(a.Path) == "actual.png").ToArray();
        if (actual is not [var image] || !envelope.Artifacts.Contains(image) ||
            result.Images != null && result.Images.Actual != image)
            throw new InvalidDataException("Expected the reviewed actual image of this checkpoint.");
        return (key, image);
    }
}
