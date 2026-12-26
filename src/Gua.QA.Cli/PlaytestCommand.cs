using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Cloud.Client;
using Gua.Reporting;
using Gua.Reporting.Cloud;

namespace Gua.QA.Cli;

internal static class PlaytestCommand
{
    internal const string Usage = """
        gua-qa playtest import --config <file> --profile <id> --from <run-directory> --os <os> [--prepared <file>]
        gua-qa playtest preview --config <file> --run <id> --connection <status> [--progress] [--recording [--actions] [--states]]
        gua-qa playtest send|retry --config <file> --run <id> --approval <file>
        """;

    internal sealed record Review(int SchemaVersion, string RunId, CloudSettings Cloud, string EnvelopeSha256,
        bool ApprovedForSharing, bool ReviewedForSecrets, JsonElement Summary, PlaytestApproval[] Artifacts);

    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken token)
    {
        if (args is ["--help" or "-h"]) { Console.WriteLine(Usage); return 0; }
        try
        {
            if (args is ["import", "--config", var config, "--profile", var profile, "--from", var directory,
                "--os", var os, .. var extra] && extra is [] or ["--prepared", _])
            {
                var envelope = await PlaytestImport.ImportAsync(Settings.Read(config), profile, directory, os,
                    extra.Length == 0 ? null : extra[1], token);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    envelope.RunId, envelope.Status, envelope.ExitCode, transfer = "LocalOnly",
                    progress = envelope.PlaytestProgressSha256 != null, artifacts = envelope.Artifacts.Count
                }, Settings.Json));
                return 0;
            }
            if (args is ["preview", "--config", var path, "--run", var id, "--connection", var connection, .. var options] &&
                options.All(o => o is "--progress" or "--recording" or "--actions" or "--states") &&
                options.Distinct().Count() == options.Length)
            {
                var review = await PreviewAsync(Settings.Read(path), id, connection, options.Contains("--progress"),
                    options.Contains("--recording"), options.Contains("--actions"), options.Contains("--states"), token);
                Console.WriteLine(JsonSerializer.Serialize(review, Settings.Json));
                return 0;
            }
            if (args is ["send" or "retry", "--config", var file, "--run", var runId, "--approval", var approval])
            {
                var settings = Settings.Read(file);
                var cloud = settings.Cloud ?? throw new InvalidDataException("Configure a Cloud destination.");
                using var client = new RunnerCloudClient(new RunnerEndpoint(cloud.Origin, cloud.Project),
                    cloud.RunnerId, RunnerPermissions.SubmitRuns);
                await DeliverAsync(settings, runId, client, approval, args[0] == "retry", token);
                Console.WriteLine(runId);
                return 0;
            }
            Console.Error.WriteLine(Usage);
            return 2;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return 4; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or KeyNotFoundException or JsonException or FormatException or
            NotSupportedException or HttpRequestException or OperationCanceledException or System.ComponentModel.Win32Exception or
            System.Security.Cryptography.CryptographicException)
        {
            // Never print server responses, arbitrary JSON values, paths or credentials.
            Console.Error.WriteLine(e is InvalidDataException ? e.Message : e is HttpRequestException or OperationCanceledException
                ? "Cloud transfer interrupted. Retry with the same Run and approval."
                : "Check the Playtest export, profile, Run and current sharing approval.");
            return 3;
        }
    }

    internal static async Task<Review> PreviewAsync(Settings settings, string id, string connection,
        bool progress, bool recording, bool actions, bool states, CancellationToken token)
    {
        Settings.CheckId(id);
        if (settings.Cloud == null || !recording && (actions || states) ||
            connection is not ("ready" or "connection_failed" or "authentication_failed" or "build_mismatch" or "timed_out"))
            throw new InvalidDataException("Check the Cloud destination, connection and recording selection.");
        var runs = Path.Combine(settings.StateDirectory, "runs");
        if (!File.Exists(Path.Combine(runs, id, "envelope.json"))) throw new InvalidDataException("Import the Playtest Run first.");
        var report = new LocalReport(runs, id);
        using var file = report.OpenArtifact("envelope.json");
        var digest = PlaytestImport.Digest(await PlaytestImport.ReadAsync(file, 128 * 1024, token));
        var envelope = await report.ReadEnvelopeAsync(token);
        var env = envelope.Environment;
        if (!settings.Profiles.TryGetValue(env.ProfileId, out var profile) || profile.Test.Type != "playtest" ||
            profile.DeviceId != env.DeviceId || profile.Output != "cloud" || recording && !profile.DeclarePlaytestRecording ||
            profile.Source is Existing source && (!string.Equals(source.Sha256, env.BuildSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(source.CommitSha, envelope.CommitSha, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The selected profile does not permit this Playtest transfer.");
        JsonElement? selected = progress && envelope.PlaytestProgressSha256 is {} hash
            ? await PlaytestImport.ReadProgressAsync(report, token, hash) : null;
        if (progress && selected == null) throw new InvalidDataException("No reviewed Checkpoint projection for this Run.");
        var snapshot = await report.ReadPlaytestSnapshotAsync(selected, token);
        var identity = snapshot.Identity ?? throw new InvalidDataException("Missing Playtest identity.");
        snapshot.Progress?.RequireSharingApproval();
        var result = await PlaytestImport.ReadResultAsync(report, envelope, token);
        if (result.Status == "Passed" && connection != "ready")
            throw new InvalidDataException("Connection does not match this Playtest result.");
        var summary = JsonSerializer.SerializeToNode(new
        {
            schemaVersion = 1, runId = id, trigger = "manual", identity.BuildId, envelope.CommitSha,
            identity.ScenarioId, identity.DefinitionVersion, identity.ScenarioSha256, identity.EnvironmentSha256,
            device = new { id = "device-" + env.DeviceId.ToString("N"), os = env.Platform },
            result, cli = new { runId = id, result.Status, result.Reason, result.PostProcessingComplete, envelope.ExitCode },
            connection, report = (object?)null
        }, Settings.Json)!.AsObject();
        if (selected.HasValue) summary["playtestProgress"] = JsonObject.Create(selected.Value);
        var files = new List<PlaytestApproval>();
        if (recording)
        {
            var evidence = snapshot.Evidence;
            if (evidence?.Timeline == null || actions && evidence.Actions == null || states && evidence.States == null)
                throw new InvalidDataException("Selected recording or history is missing.");
            summary["recording"] = new JsonObject { ["status"] = "pending", ["videoSha256"] = evidence.Timeline.Video.Sha256 };
            foreach (var a in evidence.Artifacts.OrderBy(a => a.Kind, StringComparer.Ordinal))
                if (a.Kind is PlaytestEvidence.VideoKind or PlaytestEvidence.TimelineKind ||
                    a.Kind == PlaytestEvidence.ActionsKind && actions || a.Kind == PlaytestEvidence.StatesKind && states)
                    files.Add(new(a.Kind, a.ArtifactId!.Value, a.Bytes, a.Sha256));
        }
        var body = JsonSerializer.SerializeToElement(summary);
        if (ReviewedAnalysis.ContainsLikelySecret(body.GetRawText())) throw new InvalidDataException("Review sensitive fields.");
        return new(1, id, settings.Cloud, digest, false, false, body, [.. files]);
    }

    internal static async Task DeliverAsync(Settings settings, string id, RunnerCloudClient client,
        string approval, bool retry, CancellationToken token)
    {
        Settings.CheckId(id);
        var cloud = settings.Cloud ?? throw new UnauthorizedAccessException();
        if (client.RegistrationKey != new RunnerEndpoint(cloud.Origin, cloud.Project).RegistrationKey(cloud.RunnerId))
            throw new UnauthorizedAccessException();
        var path = Path.GetFullPath(approval);
        var runs = Path.Combine(settings.StateDirectory, "runs");
        FileStream Open()
        {
            PlaytestDelivery.CheckApprovalPath(runs, path);
            return File.OpenRead(path);
        }

        byte[] bytes;
        using (var input = Open()) bytes = await PlaytestImport.ReadAsync(input, 512 * 1024, token);
        var review = JsonSerializer.Deserialize<Review>(PlaytestImport.JsonBytes(bytes).Span, Settings.Json);
        if (review is not { SchemaVersion: 1, ApprovedForSharing: true, ReviewedForSecrets: true } ||
            review.Cloud != cloud || review.RunId != id || review.Artifacts.Any(a => a == null))
            throw new UnauthorizedAccessException();
        bool Includes(string kind) => review.Artifacts.Any(a => a.Kind == kind);
        var recording = Includes(PlaytestEvidence.VideoKind);
        var projection = await PreviewAsync(settings, id, review.Summary.GetProperty("connection").GetString()!,
            review.Summary.TryGetProperty("playtestProgress", out _), recording,
            Includes(PlaytestEvidence.ActionsKind), Includes(PlaytestEvidence.StatesKind), token);
        if (review.EnvelopeSha256 != projection.EnvelopeSha256 || !JsonElement.DeepEquals(review.Summary, projection.Summary) ||
            !review.Artifacts.SequenceEqual(projection.Artifacts))
            throw new InvalidDataException("The reviewed Run, summary or files changed.");

        // Use a digest, never a path or the approval document itself, as the queue policy.
        var key = "review:" + PlaytestImport.Digest(bytes);
        var report = new LocalReport(runs, id);
        var profileId = (await report.ReadEnvelopeAsync(token)).Environment.ProfileId;
        async Task<IAsyncDisposable?> Authorize(CancellationToken ct)
        {
            var config = PlaytestDelivery.HoldProfile(settings, profileId, recording);
            FileStream? current = null;
            try
            {
                current = Open();
                var permission = await PlaytestImport.ReadAsync(current, 512 * 1024, ct);
                if (!bytes.AsSpan().SequenceEqual(permission))
                    throw new UnauthorizedAccessException();
                return new PlaytestDelivery.Lease(config, current);
            }
            catch { current?.Dispose(); config.Dispose(); throw; }
        }

        var queue = new RunOutbox(settings.StateDirectory);
        await using (await Authorize(token))
            await queue.PreparePlaytestDeliveryAsync(projection.Summary, client.RegistrationKey, key, projection.Artifacts, retry, token);
        await queue.SendSummaryAsync(id, client, (body, policy, ct) =>
            policy == key && JsonElement.DeepEquals(body, projection.Summary) ? Authorize(ct) : throw new UnauthorizedAccessException(), token);
        if (recording)
            await queue.SendPlaytestEvidenceAsync(id, client, (request, ct) =>
                request.PolicyKey == key && request.Artifacts.SequenceEqual(projection.Artifacts)
                    ? Authorize(ct) : throw new UnauthorizedAccessException(), token);
    }
}
