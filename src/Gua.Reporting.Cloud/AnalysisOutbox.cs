using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gua.Cloud.Client;

namespace Gua.Reporting.Cloud;

// Only this projection may leave the machine. No paths, raw event values, model requests or opaque metadata.
public sealed record AnalysisRange(long StartUs, long EndUs);
public sealed record AnalysisAsset(string Sha256, long Bytes, string? Checkpoint, string? Role);
public sealed record AnalysisScope(string Mode, string[] Events, int BeforeSeconds, int AfterSeconds, int Fps, bool Audio);
public sealed record AnalysisSourceReview(string RunId, string EnvelopeSha256, AnalysisAsset[] Media, long DurationUs,
    string Audio, AnalysisRange[] Selected, AnalysisRange[] Unanalyzed, int[] UnanalyzedImages);
public sealed record AnalysisEvidence(int Asset, AnalysisRange? Range, int? FirstFrame, int? LastFrame, string Audio);
public sealed record AnalysisScene(AnalysisEvidence? Target, AnalysisEvidence? Baseline, string Observation, string Motion,
    string Sound, string Inference, string Difference);
public sealed record ReviewedAnalysis(Guid AnalysisId, string Status, string Model, string Effort, AnalysisScope Scope,
    AnalysisSourceReview Target, AnalysisSourceReview? Baseline, AnalysisScene[] Scenes)
{
    // A backstop for common accidental disclosures. Explicit human review is still required.
    public static bool ContainsLikelySecret(string value) => Regex.IsMatch(value,
        @"(?i)(?:^|[^a-z0-9])(?:sk-[a-z0-9_-]{8,}|bearer\s+\S+|(?:api[-_ ]?key|password|access[-_ ]?token)\s*[:=]\s*\S+|" +
        @"(?:gh[pousr]|github_pat|grc|grun|gjob|grat|gbase|ganl|gai)_[a-z0-9_-]{12,})",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
}

public sealed partial class RunOutbox
{
    private string AnalysisQueue => Path.Combine(stateDirectory, "analysis-outbox");
    private sealed record AnalysisEntry(string Registration, string ApprovalHash, string BodyHash, bool Delivered);

    private async Task<object> PublishedSourceAsync(AnalysisSourceReview source, RunnerCloudClient client, CancellationToken token)
    {
        CheckId(source.RunId);
        var report = Report(source.RunId);
        if (await EnvelopeHashAsync(report, token) != source.EnvelopeSha256)
            throw new InvalidDataException("The reviewed Run changed.");
        var envelope = await report.ReadEnvelopeAsync(token);
        bool playtest = envelope.TestType == "playtest";
        var summary = PreparedRun(source.RunId, client.RegistrationKey, playtest);
        var commit = summary.TryGetProperty("commitSha", out var sha) ? sha.GetString() : null;
        if (!string.Equals(commit, envelope.CommitSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Commit mismatch.");

        object? identity = null;
        string? timelineSha256 = null;
        if (playtest)
        {
            var evidence = await report.ReadPlaytestEvidenceAsync(token) ?? throw new InvalidDataException();
            var published = LoadEvidence(source.RunId);
            var id = evidence.Identity;
            MatchSummary(summary, id);
            if (!published.Delivered || published.Request.Registration != client.RegistrationKey ||
                published.EnvelopeHash != source.EnvelopeSha256 || published.Request.Identity != id ||
                evidence.Timeline is not {} timeline || source.Media is not [var video] ||
                video.Sha256 != timeline.Video.Sha256 || video.Bytes != timeline.Video.Bytes ||
                video.Checkpoint != null || video.Role != null)
                throw new InvalidDataException("Recording not associated with the submitted Run.");
            var movie = published.Receipts.Single(r => r.ArtifactId == timeline.Video.ArtifactId).Asset;
            var index = published.Receipts.Single(r => r.ArtifactId == timeline.ArtifactId).Asset;
            // Cloud indexes use server-assigned media IDs, so the local timeline digest is not the wire digest.
            if (movie.Sha256 != video.Sha256 || movie.Bytes != video.Bytes ||
                Convert.ToHexStringLower(SHA256.HashData(TimelineBytes(summary, evidence, published.Request, movie))) != index.Sha256)
                throw new InvalidDataException("Timeline receipt mismatch.");
            timelineSha256 = index.Sha256;
            identity = new { id.ScenarioId, id.DefinitionVersion, id.ScenarioSha256, id.BuildId, id.EnvironmentSha256 };
        }
        else
        {
            if (envelope.TestType is not ("ui" or "visual") || source.DurationUs != 0 ||
                summary.GetProperty("testType").GetString() != envelope.TestType ||
                summary.GetProperty("environment").GetProperty("buildSha256").GetString() != envelope.Environment.BuildSha256.ToLowerInvariant())
                throw new InvalidDataException("Unexpected QA Run.");
            var artifacts = new ArtifactOutbox(stateDirectory, client);
            foreach (var image in source.Media)
            {
                if (!artifacts.PublishedImage(source.RunId, image, summary))
                    throw new InvalidDataException("Image not associated with the submitted Run.");
            }
        }
        return new
        {
            source.RunId, envelope.TestType, commitSha = commit, buildSha256 = envelope.Environment.BuildSha256.ToLowerInvariant(),
            identity, source.Media, timelineSha256, source.DurationUs, source.Audio, source.Selected,
            source.Unanalyzed, source.UnanalyzedImages
        };
    }

    // The outbox stores only digests. Retry reconstructs the same projection under freshly checked consent.
    public async Task SendReviewedAnalysisAsync(ReviewedAnalysis analysis, string approvalHash,
        RunnerCloudClient client, bool retry, Func<CancellationToken, Task<IAsyncDisposable?>> authorize,
        CancellationToken token = default)
    {
        if (analysis.AnalysisId == Guid.Empty || analysis.Target.RunId == analysis.Baseline?.RunId ||
            analysis.Status is not ("completed" or "partial") || analysis.Scenes.Length == 0 ||
            !Regex.IsMatch(approvalHash, @"\A[a-f0-9]{64}\z") ||
            analysis.Scenes.Any(s => new[] { s.Observation, s.Motion, s.Sound, s.Inference, s.Difference }
                .Any(t => t.Length > 1000 || t.Any(char.IsControl) || ReviewedAnalysis.ContainsLikelySecret(t))))
            throw new InvalidDataException("Invalid analysis approval.");
        await using (var check = await authorize(token) ?? throw new UnauthorizedAccessException()) { }
        var body = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 1, analysis.AnalysisId, approvedForSharing = true, reviewedForSecrets = true,
            analysis.Status, analysis.Model, analysis.Effort, analysis.Scope,
            target = await PublishedSourceAsync(analysis.Target, client, token),
            baseline = analysis.Baseline == null ? null : await PublishedSourceAsync(analysis.Baseline, client, token),
            analysis.Scenes
        }, JsonSerializerOptions.Web);
        var data = JsonSerializer.SerializeToUtf8Bytes(body);
        if (data.Length > 512 * 1024 || ReviewedAnalysis.ContainsLikelySecret(body.GetRawText()))
            throw new InvalidDataException("Invalid analysis projection or size.");
        var expected = new AnalysisEntry(client.RegistrationKey, approvalHash, Convert.ToHexStringLower(SHA256.HashData(data)), false);
        var key = analysis.AnalysisId.ToString("D");
        if (Directory.CreateDirectory(AnalysisQueue).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Linked analysis queue.");
        using var owner = new FileStream(Path.Combine(AnalysisQueue, key + ".lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);
        if (retry)
        {
            var entry = JsonSerializer.Deserialize<AnalysisEntry>(
                await File.ReadAllBytesAsync(Path.Combine(AnalysisQueue, key + ".json"), token), Strict);
            if (entry == null || entry with { Delivered = false } != expected)
                throw new InvalidDataException("Destination, approval or result changed.");
            if (entry.Delivered) return;
        }
        else Save(AnalysisQueue, key, expected, replace: false);

        await client.SubmitAnalysisAsync(analysis.Target.RunId, analysis.AnalysisId, body, authorize, token);
        Save(AnalysisQueue, key, expected with { Delivered = true }, replace: true);
    }
}
