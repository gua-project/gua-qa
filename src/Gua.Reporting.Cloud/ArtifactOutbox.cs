using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gua.Cloud.Client;

namespace Gua.Reporting.Cloud;

public sealed class ArtifactOutbox(string stateDirectory, RunnerCloudClient client)
{
    // Runner-owned storage, outside the directory given to the product adapter.
    private string Queue => Path.Combine(stateDirectory, "artifact-outbox", client.RegistrationKey);

    private sealed record Approval(string RunId, string Kind, string Sha256, string? Checkpoint = null, string? Role = null)
    {
        public string Key()
        {
            if (!Regex.IsMatch(RunId, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,127}\z") ||
                !Regex.IsMatch(Sha256, @"\A[0-9a-f]{64}\z")) throw new InvalidDataException("Invalid artifact approval.");
            _ = ArtifactContent.MaxBytes(Kind);
            if (Checkpoint != null || Role != null)
            {
                if (Kind != "image" || Checkpoint == null || !Regex.IsMatch(Checkpoint, @"\A[A-Za-z0-9_-]{1,128}\z") ||
                    Role is not ("actual" or "expected" or "diff")) throw new InvalidDataException("Invalid Visual approval.");
                return "visual-" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
            }
            return RunId + "." + Kind + "." + Sha256;
        }
    }

    // Only completed transfers for this registration and this exact Run are eligible.
    public IReadOnlyList<Guid> CompletedIds(string runId)
    {
        if (!Regex.IsMatch(runId, @"\A[A-Za-z0-9_-]{1,128}\z")) throw new ArgumentException("Invalid run ID.");
        if (!Directory.Exists(Queue)) return [];
        var ids = new SortedSet<Guid>();
        foreach (string receipt in Directory.EnumerateFiles(Queue, runId + ".*.receipt"))
        {
            var parts = Path.GetFileName(receipt).Split('.');
            if (parts.Length != 4 || parts[0] != runId || parts[3] != "receipt") continue;
            _ = new Approval(runId, parts[1], parts[2]).Key();
            if (!Guid.TryParseExact(File.ReadAllText(receipt), "D", out var id) || id == Guid.Empty)
                throw new InvalidDataException("Invalid completed artifact ID.");
            ids.Add(id);
            if (ids.Count > 32) throw new InvalidDataException("A QA Run can reference at most 32 completed artifacts.");
        }
        return ids.ToArray();
    }

    public Task<string> SendReviewedAsync(string runId, string kind, string sha256, CancellationToken token = default) =>
        SendAsync(new(runId, kind, sha256.ToLowerInvariant()), token);

    internal bool PublishedImage(string runId, AnalysisAsset image, JsonElement summary)
    {
        var key = new Approval(runId, "image", image.Sha256, image.Checkpoint, image.Role).Key();
        var receipt = Path.Combine(Queue, key + ".receipt");
        if (!File.Exists(receipt) || !Guid.TryParseExact(File.ReadAllText(receipt), "D", out var id) || id == Guid.Empty)
            return false;
        return image.Checkpoint != null || summary.GetProperty("artifacts").EnumerateArray().Any(a => a.GetGuid() == id);
    }

    public Task<string> SendReviewedVisualAsync(string runId, string checkpoint, string role, string sha256,
        CancellationToken token = default) =>
        SendAsync(new(runId, "image", sha256.ToLowerInvariant(), checkpoint, role), token);

    private async Task<string> SendAsync(Approval approval, CancellationToken token)
    {
        var key = approval.Key();
        Directory.CreateDirectory(Queue);
        using var owner = Lock(key);
        string receipt = Path.Combine(Queue, key + ".receipt");
        if (File.Exists(receipt)) return await File.ReadAllTextAsync(receipt, token);
        var bytes = await ReadApprovedAsync(approval, token);
        string pending = Path.Combine(Queue, key + ".pending");
        await WriteAsync(pending, JsonSerializer.Serialize(approval), token);
        return await DeliverAsync(approval, bytes, pending, receipt, token);
    }

    public async Task RetryAsync(CancellationToken token = default)
    {
        if (!Directory.Exists(Queue)) return;
        List<Exception> failures = [];
        foreach (string pending in Directory.EnumerateFiles(Queue, "*.pending"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string key = Path.GetFileNameWithoutExtension(pending);
                using var owner = Lock(key);
                if (!File.Exists(pending)) continue;
                string receipt = Path.Combine(Queue, key + ".receipt");
                if (File.Exists(receipt)) { File.Delete(pending); continue; }
                var approval = JsonSerializer.Deserialize<Approval>(await File.ReadAllTextAsync(pending, token));
                if (approval == null || approval.Key() != key) throw new InvalidDataException("Invalid pending approval.");
                await DeliverAsync(approval, await ReadApprovedAsync(approval, token), pending, receipt, token);
            }
            catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or JsonException ||
                e is OperationCanceledException && !token.IsCancellationRequested)
            {
                failures.Add(e);
            }
        }
        if (failures.Count != 0) throw new IOException($"{failures.Count} artifact transfer(s) remain pending.", failures[0]);
    }

    private FileStream Lock(string key) =>
        new(Path.Combine(Queue, key + ".lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);

    private static bool MatchesSubmittedCheckpoint(JsonElement body, VisualCheckpoint point)
    {
        if (body.GetProperty("testType").GetString() != "visual" ||
            !body.TryGetProperty("visualCheckpoints", out var checkpoints) ||
            checkpoints.EnumerateArray().Where(c => c.GetProperty("id").GetString() == point.Id)
                .Take(2).ToArray() is not [var submitted]) return false;
        var component = submitted.TryGetProperty("component", out var data)
            ? data.Deserialize<VisualComponent>(JsonSerializerOptions.Web) : null;
        var baseline = submitted.TryGetProperty("baselineSha256", out var sha) ? sha.GetString() : null;
        return submitted.GetProperty("reason").GetString() == point.Reason &&
            submitted.GetProperty("status").GetString() == point.Status &&
            baseline == point.BaselineSha256 && component == point.Component;
    }

    private async Task<byte[]> ReadApprovedAsync(Approval approval, CancellationToken token)
    {
        var report = new LocalReport(Path.Combine(stateDirectory, "runs"), approval.RunId);
        var envelope = await report.ReadEnvelopeAsync(token);
        VisualComponent? component = null;
        var matches = envelope.Artifacts.Where(a => a.RunId == approval.RunId &&
            approval.Sha256.Equals(a.Sha256, StringComparison.OrdinalIgnoreCase));
        if (approval.Checkpoint != null)
        {
            var body = new RunOutbox(stateDirectory).PreparedRun(approval.RunId, client.RegistrationKey, false);
            var points = envelope.VisualCheckpoints?.Where(p => p.Id == approval.Checkpoint).ToArray();
            if (envelope.TestType != "visual" || points is not [var point] ||
                !MatchesSubmittedCheckpoint(body, point) ||
                point.Reason is "not_run" or "capture_failed" or "unreachable")
                throw new InvalidDataException("Expected a submitted Visual comparison.");
            component = point.Component;
            var image = approval.Role switch
            {
                "actual" => point.Images?.Actual,
                "expected" => point.Images?.Expected,
                _ => point.Images?.Diff
            };
            // Full-screen-only reports omit Images. A match normally has only actual.png.
            bool implicitRoles = point.Images == null && point.Component == null;
            bool useBaseline = implicitRoles && approval.Role == "expected" &&
                !point.Artifacts.Any(a => a.Kind == "image" && Path.GetFileName(a.Path) == "expected.png");
            matches = matches.Where(a =>
                (implicitRoles || image == a) &&
                (point.Component == null || a.Kind == "approved-baseline" ||
                    a.Path.StartsWith($"visual/check-{point.Id}/", StringComparison.Ordinal)) &&
                (a.Kind == "image" && point.Artifacts.Contains(a) && Path.GetFileName(a.Path) == approval.Role + ".png" ||
                 a.Kind == "approved-baseline" && approval.Role == "expected" &&
                    (a == image || useBaseline && a.Path == $"baseline/test-{point.Id}/env-{point.Environment}.png")) &&
                (approval.Role != "expected" || approval.Sha256.Equals(point.BaselineSha256, StringComparison.OrdinalIgnoreCase)));
        }
        else matches = matches.Where(a => a.Kind == approval.Kind);
        if (matches.Take(2).ToArray() is not [var entry])
            throw new InvalidDataException("Expected one approved reference in the saved envelope.");
        if (approval.Checkpoint == null && approval.Kind == "image" && envelope.VisualCheckpoints?.Any(p =>
            p.Component != null && p.Artifacts.Contains(entry)) == true)
            throw new InvalidDataException("Share a component image with its checkpoint and role.");
        var bytes = await report.ReadVerifiedAsync(entry, ArtifactContent.MaxBytes(approval.Kind), token);
        ArtifactContent.Validate(approval.RunId, approval.Kind, bytes);
        if (component != null)
        {
            // Recheck the actual upload snapshot before even reserving storage.
            // Reject a replaced full frame locally, before Cloud could receive it.
            if (component.Failure != null || component.Crop is not {} crop ||
                crop.Width != component.Target.Width || crop.Height != component.Target.Height ||
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)) != crop.Width ||
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)) != crop.Height)
                throw new InvalidDataException("Reviewed image does not match the submitted component crop.");
            crop.Validate(component.FrameWidth, component.FrameHeight);
        }
        return bytes;
    }

    private async Task<string> DeliverAsync(Approval approval, byte[] bytes, string pending, string receipt, CancellationToken token)
    {
        var id = await client.UploadArtifactAsync(approval.RunId, approval.Kind, bytes, approval.Sha256, true, token);
        if (approval.Checkpoint != null)
        {
            if (!Guid.TryParseExact(id, "D", out var artifact)) throw new InvalidDataException("Invalid image ID.");
            await client.AttachVisualImageAsync(approval.RunId, approval.Checkpoint, approval.Role!, artifact, true, token);
        }
        await WriteAsync(receipt, id, token);
        File.Delete(pending);
        return id;
    }

    private async Task WriteAsync(string path, string content, CancellationToken token)
    {
        string stage = Path.Combine(Queue, Path.GetRandomFileName());
        try
        {
            await File.WriteAllTextAsync(stage, content, token);
            File.Move(stage, path, true);
        }
        finally { File.Delete(stage); }
    }
}
