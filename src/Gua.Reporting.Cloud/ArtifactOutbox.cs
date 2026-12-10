using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gua.Cloud.Client;

namespace Gua.Reporting.Cloud;

public sealed class ArtifactOutbox(string stateDirectory, RunnerCloudClient client)
{
    // Runner-owned storage, outside the directory given to the product adapter.
    private string Queue => Path.Combine(stateDirectory, "artifact-outbox", client.RegistrationKey);

    private sealed record Approval(string RunId, string Kind, string Sha256)
    {
        public string Key()
        {
            if (!Regex.IsMatch(RunId, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,127}\z") ||
                !Regex.IsMatch(Sha256, @"\A[0-9a-f]{64}\z")) throw new InvalidDataException("Invalid artifact approval.");
            _ = ArtifactContent.MaxBytes(Kind);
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

    public async Task<string> SendReviewedAsync(string runId, string kind, string sha256, CancellationToken token = default)
    {
        var approval = new Approval(runId, kind, sha256.ToLowerInvariant());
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

    private async Task<byte[]> ReadApprovedAsync(Approval approval, CancellationToken token)
    {
        var report = new LocalReport(Path.Combine(stateDirectory, "runs"), approval.RunId);
        using var envelope = report.OpenArtifact("envelope.json");
        using var document = await JsonDocument.ParseAsync(envelope, cancellationToken: token);
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1 || root.GetProperty("runId").GetString() != approval.RunId)
            throw new InvalidDataException("Unexpected run envelope.");
        var matches = root.GetProperty("artifacts").EnumerateArray().Where(a =>
            a.GetProperty("runId").GetString() == approval.RunId && a.GetProperty("kind").GetString() == approval.Kind &&
            approval.Sha256.Equals(a.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1) throw new InvalidDataException("Expected one approved reference in the saved envelope.");
        var entry = matches[0];
        long size = entry.GetProperty("bytes").GetInt64();
        if (size <= 0 || size > ArtifactContent.MaxBytes(approval.Kind)) throw new InvalidDataException("Invalid artifact size.");
        using var input = report.OpenArtifact(entry.GetProperty("path").GetString() ?? throw new InvalidDataException("Missing artifact path."));
        if (input.Length != size) throw new InvalidDataException("Artifact size changed.");
        var bytes = new byte[(int)size];
        await input.ReadExactlyAsync(bytes, token);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != approval.Sha256)
            throw new InvalidDataException("Artifact changed since approval.");
        ArtifactContent.Validate(approval.RunId, approval.Kind, bytes);
        return bytes;
    }

    private async Task<string> DeliverAsync(Approval approval, byte[] bytes, string pending, string receipt, CancellationToken token)
    {
        var id = await client.UploadArtifactAsync(approval.RunId, approval.Kind, bytes, approval.Sha256, true, token);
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
