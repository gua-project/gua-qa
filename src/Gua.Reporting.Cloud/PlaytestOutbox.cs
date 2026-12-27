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
        var evidence = await ValidateProjectionAsync(report, summary, token, policyKey);
        CheckRecording(summary, evidence, required: false);
        PrepareSummary(summary, registration, policyKey);
    }

    private static async Task<PlaytestEvidence?> ValidateProjectionAsync(LocalReport report, JsonElement summary,
        CancellationToken token, string? summaryPolicy = null)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in summary.EnumerateObject())
            if (!fields.Add(field.Name)) throw new InvalidDataException("Duplicate Playtest summary field.");
        var hasProgress = summary.TryGetProperty("playtestProgress", out var progress);
        var snapshot = await report.ReadPlaytestSnapshotAsync(hasProgress ? progress : null, token);
        if (snapshot.Identity != null) MatchSummary(summary, snapshot.Identity);
        snapshot.Progress?.RequireSharingApproval();
        if (summaryPolicy != null)
            CheckReviewedSummary(summary, snapshot.Envelope, summaryPolicy, allowReportReceipt: true);
        if (summary.TryGetProperty("recording", out _) || hasProgress)
        {
            if (!summary.TryGetProperty("commitSha", out var commit) ||
                commit.ValueKind is not (JsonValueKind.Null or JsonValueKind.String) ||
                !string.Equals(commit.GetString(), snapshot.Envelope.CommitSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Commit mismatch.");
        }
        return snapshot.Evidence;
    }

    public async Task PrepareReviewedPlaytestAsync(string runId, string registration, string policyKey,
        IReadOnlyList<PlaytestApproval> approvals, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration);
        ArgumentNullException.ThrowIfNull(approvals);
        var summary = PreparedRun(runId, registration, summary: true, requireDelivery: false);
        var report = Report(runId);
        var entry = await ReviewAsync(report, summary, registration, policyKey, approvals, token);
        Directory.CreateDirectory(EvidenceQueue);
        Save(EvidenceQueue, runId, entry, replace: false);
    }

    private static async Task<EvidenceEntry> ReviewAsync(LocalReport report, JsonElement summary, string registration,
        string policyKey, IReadOnlyList<PlaytestApproval> approvals, CancellationToken token)
    {
        var hash = await EnvelopeHashAsync(report, token);
        var evidence = await ValidateProjectionAsync(report, summary, token)
            ?? throw new InvalidDataException("Run has no review evidence.");
        var request = new PlaytestSharingRequest(registration, policyKey, evidence.Identity,
            approvals.OrderBy(a => a?.Kind, StringComparer.Ordinal).ToArray());
        var files = Selected(request, evidence);
        CheckRecording(summary, evidence, required: true);
        var video = files.Single(f => f.Kind == PlaytestEvidence.VideoKind);
        _ = TimelineBytes(summary, evidence, request, new(Guid.Empty, video.Sha256, video.Bytes));
        ArtifactContent.Validate(report.RunId, "video", await report.ReadVerifiedAsync(video, ArtifactContent.MaxBytes("video"), token));
        return Snapshot(request, hash, [], false);
    }

    // Keep both checkpoint summaries and combined deliveries closed to private Playtest fields.
    // Progress and the recording declaration have their own strict parsers below.
    private static void CheckReviewedSummary(JsonElement summary, ReportEnvelope envelope, string policyKey,
        bool allowReportReceipt = false)
    {
        static bool Scalars(JsonElement value, params string[] names)
        {
            if (value.ValueKind != JsonValueKind.Object) return false;
            var remaining = new HashSet<string>(names, StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
                if (!remaining.Remove(field.Name) || field.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    return false;
            return remaining.Count == 0;
        }
        foreach (var field in summary.EnumerateObject())
        {
            bool allowed = field.Name switch
            {
                "schemaVersion" or "playtestProgress" or "recording" => true,
                "runId" or "buildId" or "scenarioId" or "definitionVersion" or "scenarioSha256" or
                    "environmentSha256" => field.Value.ValueKind == JsonValueKind.String,
                "commitSha" => field.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null,
                "trigger" => field.Value.GetString() is "manual" or "automatic",
                "connection" => field.Value.GetString() is "ready" or "connection_failed" or "authentication_failed"
                    or "build_mismatch" or "timed_out",
                "report" => field.Value.ValueKind == JsonValueKind.Null ||
                    allowReportReceipt && Scalars(field.Value, "sha256", "bytes") &&
                    field.Value.GetProperty("sha256").GetString() is { Length: 64 } hash &&
                    hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
                    field.Value.GetProperty("bytes").TryGetInt64(out var size) && size is > 0 and <= 9_007_199_254_740_991,
                "device" => Scalars(field.Value, "id", "os"),
                "result" => Scalars(field.Value, "runId", "status", "reason", "origin", "postProcessingComplete"),
                "cli" => Scalars(field.Value, "runId", "status", "reason", "postProcessingComplete", "exitCode"),
                _ => false
            };
            if (!allowed) throw new InvalidDataException("Unexpected field in the reviewed Playtest summary.");
        }
        var result = summary.GetProperty("result");
        var cli = summary.GetProperty("cli");
        if (result.GetProperty("runId").GetString() != envelope.RunId ||
            result.GetProperty("status").GetString()?.ToLowerInvariant() != envelope.Status ||
            cli.GetProperty("exitCode").GetInt32() != envelope.ExitCode ||
            !string.Equals(summary.GetProperty("commitSha").GetString(), envelope.CommitSha, StringComparison.OrdinalIgnoreCase) ||
            new[] { "runId", "status", "reason", "postProcessingComplete" }.Any(key =>
                !JsonElement.DeepEquals(cli.GetProperty(key), result.GetProperty(key))))
            throw new InvalidDataException("Playtest result and summary disagree.");
        if (ReviewedAnalysis.ContainsLikelySecret(policyKey) || ReviewedAnalysis.ContainsLikelySecret(JsonSerializer.Serialize(summary)))
            throw new InvalidDataException("Check the Playtest review for sensitive fields.");
    }

    // A single reviewed operation can span two durable queues. Validate the entire selection before
    // publishing either part. On restart only the gap between the two create-only writes can be filled.
    public async Task PreparePlaytestDeliveryAsync(JsonElement summary, string registration, string policyKey,
        IReadOnlyList<PlaytestApproval> approvals, bool retry, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registration);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyKey);
        ArgumentNullException.ThrowIfNull(approvals);
        var id = summary.GetProperty("runId").GetString() ?? throw new InvalidDataException("Missing Run ID.");
        CheckId(id);
        var report = Report(id);
        if (summary.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidDataException("Expected a Playtest v1 summary.");
        CheckReviewedSummary(summary, await report.ReadEnvelopeAsync(token), policyKey);
        EvidenceEntry? selected = null;
        if (approvals.Count > 0) selected = await ReviewAsync(report, summary, registration, policyKey, approvals, token);
        else
        {
            await ValidateProjectionAsync(report, summary, token);
            CheckRecording(summary, null, required: false);
        }
        token.ThrowIfCancellationRequested();
        if (retry)
        {
            using var input = File.Open(Path.Combine(SummaryQueue, id + ".json"), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            var entry = JsonSerializer.Deserialize<Entry>(input, Strict);
            if (entry is not { Frozen: true } || entry.Registration != registration || entry.PolicyKey != policyKey ||
                entry.SummaryHash != SummaryHash(summary, registration, policyKey) ||
                !JsonElement.DeepEquals(entry.Body, summary))
                throw new InvalidDataException("Approved Playtest summary changed.");
        }
        else PrepareSummary(summary, registration, policyKey);
        if (selected == null) return;
        Directory.CreateDirectory(EvidenceQueue);
        if (retry && File.Exists(Path.Combine(EvidenceQueue, id + ".json")))
        {
            var entry = LoadEvidence(id);
            if (Snapshot(entry.Request, entry.EnvelopeHash, [], false).Hash != selected.Hash)
                throw new InvalidDataException("Approved Playtest recording changed.");
            return;
        }
        Save(EvidenceQueue, id, selected, replace: false);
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
