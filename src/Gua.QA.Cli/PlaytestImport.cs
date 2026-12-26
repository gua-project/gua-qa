using System.Security.Cryptography;
using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Reporting;

namespace Gua.QA.Cli;

// Import an offline Playtest export without running the profile, game or Planner.
internal static class PlaytestImport
{
    internal const string ProgressFile = "playtest-progress.json";
    private const int MaxDocument = 16 * 1024 * 1024;
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };
    private static readonly string[] Documents = ["run", "primary", "completion", "result"];
    private static readonly Dictionary<string, string> Media = new()
    {
        [PlaytestEvidence.VideoKind] = "video/movie.mp4",
        [PlaytestEvidence.TimelineKind] = "video/timeline.json",
        [PlaytestEvidence.ActionsKind] = "video/actions.json",
        [PlaytestEvidence.StatesKind] = "video/states.json"
    };

    internal static string Digest(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    // Keep hashes over the original bytes, including a BOM from a Runner's editor.
    internal static ReadOnlyMemory<byte> JsonBytes(byte[] bytes) =>
        bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? bytes.AsMemory(3) : bytes;

    internal static async Task<JsonElement?> ReadProgressAsync(LocalReport report, CancellationToken token,
        string? expectedSha256 = null)
    {
        // Only Playtest's explicit projection. Never read Planner input, objectives or raw state as progress.
        if (expectedSha256 == null && !File.Exists(Path.Combine(report.DirectoryPath, ProgressFile))) return null;
        using var file = report.OpenArtifact(ProgressFile);
        var bytes = await ReadAsync(file, 256 * 1024, token);
        if (expectedSha256 != null && expectedSha256 != Digest(bytes))
            throw new InvalidDataException("Playtest progress changed.");
        using var doc = JsonDocument.Parse(JsonBytes(bytes), Strict);
        var value = doc.RootElement;
        if (value.TryGetProperty("details", out var details)) value = details;
        if (value.TryGetProperty("playtestProgress", out var progress)) value = progress;
        return value.ValueKind == JsonValueKind.Null ? null : value.Clone();
    }

    internal sealed record Outcome(string RunId, string Status, string Reason, string Origin, bool PostProcessingComplete);

    internal static async Task<Outcome> ReadResultAsync(LocalReport report, ReportEnvelope envelope, CancellationToken token)
    {
        var reference = envelope.Artifacts.Single(a => a.Kind == "playtest-result");
        using var doc = JsonDocument.Parse(await report.ReadVerifiedAsync(reference, MaxDocument, token), Strict);
        var value = doc.RootElement;
        var result = new Outcome(value.GetProperty("runId").GetString()!, value.GetProperty("status").GetString()!,
            value.GetProperty("reason").GetString()!, value.GetProperty("origin").GetString()!,
            value.GetProperty("postProcessing").GetProperty("complete").GetBoolean());
        ArtifactContent.Validate(report.RunId, "report", JsonSerializer.SerializeToUtf8Bytes(result, Settings.Json));
        var expected = result switch
        {
            { Status: "Passed", PostProcessingComplete: false } => 11,
            { Reason: "ExecutionError", Origin: "Runner" } => 10,
            { Status: "Passed" } => 0, { Status: "Failed" } => 1, { Status: "Invalid" } => 2,
            { Status: "TimedOut" } => 3, { Status: "Aborted" } => 4, _ => 5
        };
        if (envelope.ExitCode != expected || envelope.Status != result.Status.ToLowerInvariant() ||
            (result.Status == "Passed") != (result.Reason == "GoalSatisfied"))
            throw new InvalidDataException("Playtest verdict and CLI projection disagree.");
        return result;
    }

    internal static async Task<byte[]> ReadAsync(FileStream file, int limit, CancellationToken token)
    {
        if (file.Length < 1 || file.Length > limit) throw new InvalidDataException("Unexpected Playtest file size.");
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    private static async Task<JsonElement> DocumentAsync(LocalReport report, string name, CancellationToken token)
    {
        using var input = report.OpenArtifact(name + ".json");
        using var doc = JsonDocument.Parse(await ReadAsync(input, MaxDocument, token), Strict);
        var value = doc.RootElement;
        var kind = name == "result" ? "result" : $"playtest{char.ToUpperInvariant(name[0])}{name[1..]}Storage";
        if (value.GetProperty("runId").GetString() != report.RunId || value.GetProperty("kind").GetString() != kind ||
            value.GetProperty(name == "result" ? "schemaVersion" : "storageVersion").GetInt32() != 1)
            throw new InvalidDataException("Unexpected Playtest storage document.");
        return value.Clone();
    }

    // Only the CLI's explicit public projection is stored. Never take a path from its response.
    private static async Task<JsonElement?> ReadPreparedAsync(string? path, string id, byte[] inventory,
        bool video, JsonElement completion, CancellationToken token)
    {
        if (path == null)
        {
            if (video) throw new InvalidDataException("Supply the PlaytestVideoPrepared response for this recording.");
            return null;
        }
        using var input = File.OpenRead(path);
        if (input.Length is < 1 or > 512 * 1024) throw new InvalidDataException("Unexpected Playtest response size.");
        using var doc = await JsonDocument.ParseAsync(input, Strict, token);
        var response = doc.RootElement;
        var details = response.GetProperty("details");
        if (response.GetProperty("status").GetString() != "CommandSucceeded" ||
            response.GetProperty("code").GetString() != (video ? "PlaytestVideoPrepared" : "PlaytestProgressPrepared"))
            throw new InvalidDataException("Expected a completed Playtest export.");
        var progress = details.GetProperty("playtestProgress");
        if (video)
        {
            // VideoSharing binds the exact inventory, completion receipt and selected occurrences.
            var receipt = completion.GetProperty("video");
            var approval = JsonSerializer.SerializeToUtf8Bytes(new
            {
                artifactsSha256 = Digest(inventory), manifestSha256 = receipt.GetProperty("sha256").GetString(), progress
            }, JsonSerializerOptions.Web);
            if (details.GetProperty("runId").GetString() != id || details.GetProperty("sharing").GetString() != "PreparedForQA" ||
                details.GetProperty("transfer").GetString() != "NotSent" ||
                receipt.GetProperty("state").GetString() is not ("Saved" or "Partial") ||
                !inventory.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(details.GetProperty("files"))) ||
                details.GetProperty("approvalSha256").GetString() != Digest(approval))
                throw new InvalidDataException("Playtest approval does not match the recording and progress.");
            if (progress.ValueKind == JsonValueKind.Null) return null;
        }
        return progress.Clone();
    }

    private static string VerifyBuild(JsonElement run, Existing? existing)
    {
        var identity = run.GetProperty("identity");
        var build = identity.GetProperty("buildId").GetString() ?? throw new InvalidDataException();
        var sha = build.StartsWith("sha256-", StringComparison.Ordinal) ? build[7..] : existing?.Sha256.ToLowerInvariant();
        Settings.Hash(sha, 64);
        if (existing != null && !string.Equals(sha, existing.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Playtest build differs from the selected profile.");
        // Older storage may omit effective settings. When present they must agree with the Run.
        if (run.TryGetProperty("settings", out var settings))
        {
            var seen = new HashSet<string>();
            foreach (var setting in settings.EnumerateArray())
            {
                var name = setting.GetProperty("name").GetString();
                if (name is not ("gameExecutableSha256" or "effectiveEnvironmentSha256")) continue;
                var expected = name == "gameExecutableSha256" ? sha : identity.GetProperty("environmentSha256").GetString();
                if (!seen.Add(name) || setting.GetProperty("value").GetString() != expected)
                    throw new InvalidDataException("Playtest executable or environment differs from the Run identity.");
            }
        }
        return sha!;
    }

    internal static async Task<ReportEnvelope> ImportAsync(Settings settings, string profileId, string directory,
        string os, string? prepared, CancellationToken token)
    {
        if (!settings.Profiles.TryGetValue(profileId, out var profile) || profile.Test.Type != "playtest" ||
            profile.DeviceId is not Guid device || os is not ("Windows" or "Linux" or "macOS" or "Android" or "iOS" or "Other"))
            throw new InvalidDataException("Select a Playtest device profile and the recorded OS.");
        var folder = new DirectoryInfo(directory);
        if (!folder.Exists || folder.Parent == null) throw new DirectoryNotFoundException();
        var id = folder.Name;
        Settings.CheckId(id);
        var source = new LocalReport(folder.Parent.FullName, id);
        var runs = Directory.CreateDirectory(Path.Combine(settings.StateDirectory, "runs"));
        var destination = Path.Combine(runs.FullName, id);
        if (runs.Attributes.HasFlag(FileAttributes.ReparsePoint) || Path.Exists(destination))
            throw new InvalidDataException("Expected a new Run in a private, unlinked runs directory.");
        var stage = Path.Combine(runs.FullName, ".import-" + Guid.NewGuid().ToString("N"));
        var copy = new LocalReport(stage, id);
        try
        {
            var inventory = await CopyAsync(source, copy, token);
            var run = await DocumentAsync(copy, "run", token);
            var primary = (await DocumentAsync(copy, "primary", token)).GetProperty("result");
            var completion = await DocumentAsync(copy, "completion", token);
            var result = await DocumentAsync(copy, "result", token);
            var cause = primary.GetProperty("cause");
            var post = result.GetProperty("postProcessing");
            var reasons = completion.GetProperty("postProcessing").EnumerateArray()
                .Select(p => p.GetProperty("reason").GetString()).Distinct().ToArray();
            var status = result.GetProperty("status").GetString();
            var complete = post.GetProperty("complete").GetBoolean();
            var start = run.GetProperty("startedAt").GetDateTimeOffset();
            var finish = result.GetProperty("finishedAt").GetDateTimeOffset();
            if (start > finish || string.IsNullOrEmpty(status) || status != primary.GetProperty("status").GetString() ||
                new[] { "reason", "phase", "origin" }.Any(key => cause.GetProperty(key).GetString() != result.GetProperty(key).GetString()) ||
                !reasons.SequenceEqual(post.GetProperty("reasons").EnumerateArray().Select(p => p.GetString())) ||
                complete != reasons.All(reason => reason == "Cancelled"))
                throw new InvalidDataException("Conflicting Playtest result and completion.");
            // Preserve Playtest's primary verdict even when mandatory cleanup failed (CLI exit 11).
            var exit = status == "Passed" && !complete ? 11 : primary.GetProperty("exitCode").GetInt32();
            if (exit is < 0 or > 99 || (exit == 0) != (status == "Passed" && complete))
                throw new InvalidDataException("Inconsistent Playtest exit code.");

            var existing = profile.Source as Existing;
            var sha = VerifyBuild(run, existing);
            var progress = await ReadPreparedAsync(prepared, id, inventory, Directory.Exists(Path.Combine(copy.DirectoryPath, "video")),
                completion, token);
            var data = progress.HasValue ? JsonSerializer.SerializeToUtf8Bytes(progress.Value) : null;
            if (data != null) await File.WriteAllBytesAsync(Path.Combine(copy.DirectoryPath, ProgressFile), data, token);
            var envelope = new ReportEnvelope(id, "playtest", new(profileId, device, os, sha),
                existing?.CommitSha?.ToLowerInvariant(), start, finish, status!.ToLowerInvariant(), exit, [])
            {
                PlaytestProgressSha256 = data == null ? null : Digest(data)
            };
            await copy.SavePlaytestAsync(envelope, token);
            var snapshot = await copy.ReadPlaytestSnapshotAsync(progress, token);
            if (snapshot.Identity == null) throw new InvalidDataException("Missing Playtest identity.");
            snapshot.Progress?.RequireSharingApproval();
            await copy.SaveTransferAsync(TransferStatus.LocalOnly, token);
            token.ThrowIfCancellationRequested();
            Directory.Move(copy.DirectoryPath, destination);
            return snapshot.Envelope;
        }
        finally { Directory.Delete(stage, recursive: true); }
    }

    private static async Task<byte[]> CopyAsync(LocalReport source, LocalReport copy, CancellationToken token)
    {
        var files = new List<ArtifactReference>();
        byte[]? inventory = null;
        if (File.Exists(Path.Combine(source.DirectoryPath, "artifacts.json")))
        {
            using var manifest = source.OpenArtifact("artifacts.json");
            inventory = await ReadAsync(manifest, 64 * 1024, token);
            files = JsonSerializer.Deserialize<List<ArtifactReference>>(inventory, Settings.Json) ?? throw new InvalidDataException();
            if (files.Count is < 4 or > 8 || files.Any(f => f == null)) throw new InvalidDataException("Invalid inventory.");
        }
        else
        {
            // A direct Run without a QA video export contributes only its four documents.
            foreach (var name in Documents)
            {
                var path = name + ".json";
                using var input = source.OpenArtifact(path);
                var bytes = await ReadAsync(input, MaxDocument, token);
                files.Add(new(source.RunId, "playtest-" + name, path, bytes.Length, Digest(bytes)));
            }
            inventory = JsonSerializer.SerializeToUtf8Bytes(files, Settings.Json);
        }
        foreach (var file in files)
        {
            if (Media.TryGetValue(file.Kind, out var expected) && file.Path == expected)
                Directory.CreateDirectory(Path.Combine(copy.DirectoryPath, "video"));
            else if (!Documents.Any(n => file.Kind == "playtest-" + n && file.Path == n + ".json"))
                throw new InvalidDataException("Unexpected Playtest export path.");
            var limit = file.Kind == PlaytestEvidence.VideoKind ? ArtifactContent.MaxBytes("video") : MaxDocument;
            var bytes = await source.ReadVerifiedAsync(file, limit, token);
            await using var output = new FileStream(Path.Combine(copy.DirectoryPath, file.Path), FileMode.CreateNew, FileAccess.Write);
            await output.WriteAsync(bytes, token);
        }
        await File.WriteAllBytesAsync(Path.Combine(copy.DirectoryPath, "artifacts.json"), inventory, token);
        return inventory;
    }
}
