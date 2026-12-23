using System.Security.Cryptography;
using System.Text.Json;
using Gua.Cloud.Client;

namespace Gua.Reporting.Cloud;

// The exact set reviewed for sharing. Recording permission alone never populates this queue.
public sealed record PlaytestApproval(string Kind, Guid ArtifactId, long Bytes, string Sha256);
public sealed record PlaytestSharingRequest(string Registration, string PolicyKey, PlaytestIdentity Identity,
    IReadOnlyList<PlaytestApproval> Artifacts);

public sealed partial class RunOutbox
{
    private string EvidenceQueue => Path.Combine(stateDirectory, "playtest-evidence-outbox");
    private sealed record Receipt(Guid ArtifactId, RecordingAsset Asset);
    private sealed record EvidenceEntry(PlaytestSharingRequest Request, string EnvelopeHash,
        Receipt[] Receipts, bool Delivered, string Hash);

    private static EvidenceEntry Snapshot(PlaytestSharingRequest request, string envelopeHash, Receipt[] receipts, bool delivered)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { request, envelopeHash, receipts, delivered });
        return new(request, envelopeHash, receipts, delivered, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private LocalReport Report(string id) => new(runsDirectory ?? Path.Combine(stateDirectory, "runs"), id);

    private static async Task<string> EnvelopeHashAsync(LocalReport report, CancellationToken token)
    {
        using var input = report.OpenArtifact("envelope.json");
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token));
    }

    private static void MatchSummary(JsonElement summary, PlaytestIdentity identity)
    {
        bool Matches(string name, string value) => summary.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.String && field.GetString() == value;
        if (!summary.TryGetProperty("schemaVersion", out var version) || version.GetInt32() != 1 ||
            !Matches("runId", identity.RunId) || !Matches("scenarioId", identity.ScenarioId) ||
            !Matches("definitionVersion", identity.DefinitionVersion) || !Matches("buildId", identity.BuildId) ||
            !Matches("scenarioSha256", identity.ScenarioSha256) || !Matches("environmentSha256", identity.EnvironmentSha256))
            throw new InvalidDataException("Evidence does not match the frozen Playtest summary.");
    }

    private static ArtifactReference[] Selected(PlaytestSharingRequest request, PlaytestEvidence evidence)
    {
        if (request.Identity != evidence.Identity || request.Artifacts.Count is < 1 or > 4)
            throw new InvalidDataException("Expected approved evidence for this Run.");
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<ArtifactReference>();
        foreach (var approval in request.Artifacts)
        {
            if (approval == null || !kinds.Add(approval.Kind) ||
                evidence.Artifacts.SingleOrDefault(a => a.Kind == approval.Kind && a.ArtifactId == approval.ArtifactId &&
                    a.Bytes == approval.Bytes && a.Sha256 == approval.Sha256) is not {} file)
                throw new InvalidDataException("Approval does not match the validated evidence.");
            if (file.Kind == PlaytestEvidence.VideoKind && file.Bytes > ArtifactContent.MaxBytes("video"))
                throw new InvalidDataException("Recording exceeds the Cloud limit.");
            files.Add(file);
        }
        // Histories recorded with a video also name its index. Never disclose an
        // unapproved reference, and never upload an orphaned video or index.
        if (evidence.Timeline == null ||
            !(kinds.Contains(PlaytestEvidence.VideoKind) && kinds.Contains(PlaytestEvidence.TimelineKind)))
            throw new InvalidDataException("Review the video and its timeline together.");
        return files.ToArray();
    }

    public async Task PreparePlaytestSummaryAsync(JsonElement summary, string registration, string policyKey,
        CancellationToken token = default)
    {
        var runId = summary.GetProperty("runId").GetString() ?? throw new InvalidDataException("Missing Run ID.");
        if (summary.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidDataException("Expected a Playtest v1 summary.");
        var report = Report(runId);
        var evidence = await report.ReadPlaytestEvidenceAsync(token);
        if (evidence != null) MatchSummary(summary, evidence.Identity);
        await ValidateProjectionAsync(report, summary, token);
        CheckRecording(summary, evidence, required: false);
        PrepareSummary(summary, registration, policyKey);
    }

    private static async Task ValidateProjectionAsync(LocalReport report, JsonElement summary, CancellationToken token)
    {
        if (summary.TryGetProperty("recording", out _) || summary.TryGetProperty("playtestProgress", out _))
        {
            var envelope = await report.ReadEnvelopeAsync(token);
            if (!summary.TryGetProperty("commitSha", out var commit) ||
                commit.ValueKind is not (JsonValueKind.Null or JsonValueKind.String) ||
                !string.Equals(commit.GetString(), envelope.CommitSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Commit mismatch.");
        }
        if (summary.TryGetProperty("playtestProgress", out var progress))
        {
            await report.ValidatePlaytestProgressAsync(progress, token);
            foreach (var field in new[] { "scenarioId", "definitionVersion", "scenarioSha256" })
                if (progress.GetProperty(field).GetString() != summary.GetProperty(field).GetString())
                    throw new InvalidDataException("Scenario mismatch.");
        }
    }

    public async Task PrepareReviewedPlaytestAsync(string runId, string registration, string policyKey,
        IReadOnlyList<PlaytestApproval> approvals, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration);
        ArgumentNullException.ThrowIfNull(approvals);
        var summary = PreparedRun(runId, registration, summary: true, requireDelivery: false);
        var report = Report(runId);
        var hash = await EnvelopeHashAsync(report, token);
        var evidence = await report.ReadPlaytestEvidenceAsync(token) ?? throw new InvalidDataException("Run has no review evidence.");
        MatchSummary(summary, evidence.Identity);
        await ValidateProjectionAsync(report, summary, token);
        var request = new PlaytestSharingRequest(registration, policyKey, evidence.Identity,
            approvals.OrderBy(a => a?.Kind, StringComparer.Ordinal).ToArray());
        var files = Selected(request, evidence);
        CheckRecording(summary, evidence, required: true);
        var video = files.Single(f => f.Kind == PlaytestEvidence.VideoKind);
        _ = TimelineBytes(summary, evidence, request, new(Guid.Empty, video.Sha256, video.Bytes));
        ArtifactContent.Validate(runId, "video", await report.ReadVerifiedAsync(video, ArtifactContent.MaxBytes("video"), token));
        Directory.CreateDirectory(EvidenceQueue);
        Save(EvidenceQueue, runId, Snapshot(request, hash, [], false), replace: false);
    }

    private EvidenceEntry LoadEvidence(string id)
    {
        CheckId(id);
        using var input = File.Open(Path.Combine(EvidenceQueue, id + ".json"), FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        var entry = JsonSerializer.Deserialize<EvidenceEntry>(input, Strict);
        if (entry?.Request?.Identity?.RunId != id || entry.Receipts == null || entry.Request.Artifacts == null ||
            entry.Hash != Snapshot(entry.Request, entry.EnvelopeHash, entry.Receipts, entry.Delivered).Hash)
            throw new InvalidDataException("Invalid Playtest evidence queue entry.");
        return entry;
    }

    public IEnumerable<string> PendingPlaytestEvidenceIds(string registration)
    {
        if (!Directory.Exists(EvidenceQueue)) yield break;
        foreach (var path in Directory.EnumerateFiles(EvidenceQueue, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            var entry = LoadEvidence(id);
            if (!entry.Delivered && entry.Request.Registration == registration) yield return id;
        }
    }

    // The host re-reads consent before every upload and the final association.
    // Hold its policy lease until each operation (including token exchange) completes.
    public async Task SendPlaytestEvidenceAsync(string runId, RunnerCloudClient client,
        Func<PlaytestSharingRequest, CancellationToken, Task<IAsyncDisposable?>> authorize,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(authorize);
        CheckId(runId);
        using var owner = new FileStream(Path.Combine(EvidenceQueue, runId + ".lock"),
            FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var entry = LoadEvidence(runId);
        var request = entry.Request;
        if (request.Registration != client.RegistrationKey)
            throw new InvalidDataException("Evidence belongs to another registration.");
        if (entry.Delivered) return;
        var summary = PreparedRun(runId, client.RegistrationKey, summary: true);
        MatchSummary(summary, request.Identity);
        var report = Report(runId);
        if (await EnvelopeHashAsync(report, token) != entry.EnvelopeHash)
            throw new InvalidDataException("The saved Playtest envelope changed.");
        var evidence = await report.ReadPlaytestEvidenceAsync(token) ?? throw new InvalidDataException("Missing Playtest evidence.");
        var files = Selected(request, evidence);
        CheckRecording(summary, evidence, required: true);
        var receipts = entry.Receipts.ToDictionary(r => r.ArtifactId, r => r.Asset);
        async Task<IAsyncDisposable> Authorize()
        {
            token.ThrowIfCancellationRequested();
            return await authorize(request with { Artifacts = Array.AsReadOnly(request.Artifacts.ToArray()) }, token)
                ?? throw new UnauthorizedAccessException("Playtest evidence sharing was not approved.");
        }
        void Persist(bool delivered) => Save(EvidenceQueue, runId, Snapshot(request, entry.EnvelopeHash,
            receipts.Select(pair => new Receipt(pair.Key, pair.Value)).ToArray(), delivered), replace: true);

        async Task<RecordingAsset> Upload(Guid localId, string kind, byte[] bytes)
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (receipts.TryGetValue(localId, out var saved))
            {
                if (saved.Sha256 != hash || saved.Bytes != bytes.Length)
                    throw new InvalidDataException("Recording changed since the previous upload.");
                return saved;
            }
            await using var lease = await Authorize();
            var response = await client.UploadRecordingAsync(runId, kind, bytes, hash, token);
            if (!Guid.TryParseExact(response, "D", out var cloudId) || cloudId == Guid.Empty ||
                receipts.Values.Any(r => r.Id == cloudId))
                throw new InvalidDataException("Invalid or duplicate Cloud artifact ID.");
            var asset = new RecordingAsset(cloudId, hash, bytes.Length);
            receipts.Add(localId, asset);
            Persist(false);
            return asset;
        }

        var movie = files.Single(f => f.Kind == PlaytestEvidence.VideoKind);
        var video = await Upload(movie.ArtifactId!.Value, "video",
            await report.ReadVerifiedAsync(movie, ArtifactContent.MaxBytes("video"), token));
        var timeline = await Upload(evidence.Timeline!.ArtifactId, "timeline",
            TimelineBytes(summary, evidence, request, video));
        var manifest = JsonSerializer.SerializeToElement(new
        {
            video, timeline, reviewedForSecrets = true, approvedForSharing = true
        }, JsonSerializerOptions.Web);
        await using var association = await Authorize();
        await client.AttachPlaytestEvidenceAsync(runId, manifest, token);
        Persist(true);
    }
}
