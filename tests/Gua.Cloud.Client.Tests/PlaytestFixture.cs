using System.Security.Cryptography;
using System.Text.Json;
using Gua.Reporting;
using Gua.Reporting.Cloud;

namespace Gua.Cloud.Client.Tests;

// This fixture mirrors the four storage documents but never interprets Playtest verdicts.
internal sealed class PlaytestFixture
{
    internal readonly LocalReport Report;
    internal readonly PlaytestIdentity Identity = new("scenario-1", "menu", "v2", new string('a', 64),
        "build-42", new string('b', 64), new string('c', 64));
    internal readonly List<ArtifactReference> Files = [];
    internal PlaytestTimeline Timeline;
    internal PlaytestTrack<PlaytestAction> Actions;
    internal PlaytestTrack<PlaytestState> States;
    internal readonly ReportEnvelope Envelope;
    internal readonly JsonElement Summary;

    internal PlaytestFixture(string runsDirectory, byte[]? video = null, PlaytestIdentity? identityOverride = null)
    {
        Identity = identityOverride ?? Identity;
        Report = new(runsDirectory, Identity.RunId);
        Envelope = new(Identity.RunId, "playtest", new("desktop", Guid.NewGuid(), "Windows", Identity.BuildSha256),
            null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1), "passed", 0, []);
        var runId = Identity.RunId;
        var identity = new { Identity.ScenarioId, Identity.DefinitionVersion, Identity.ScenarioSha256, Identity.BuildId, Identity.EnvironmentSha256 };
        var result = new { runId, status = "Passed", reason = "GoalSatisfied", origin = "Condition", postProcessingComplete = true };
        Summary = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 1, runId, trigger = "manual", Identity.BuildId, commitSha = (string?)null,
            Identity.ScenarioId, Identity.DefinitionVersion, Identity.ScenarioSha256, Identity.EnvironmentSha256,
            device = new { id = "runner", os = "Windows" }, connection = "ready", result,
            cli = new { runId, result.status, result.reason, result.postProcessingComplete, exitCode = 0 }, report = (object?)null
        }, JsonSerializerOptions.Web);
        WriteJson("run", new { runId, identity, privateData = "private run" });
        WriteJson("primary", new { runId, privateData = "private observation" });
        WriteJson("completion", new { runId, privateData = "private path" });
        WriteJson("result", result);
        // Container-level fixture. The optional ffmpeg integration supplies an actual VFR recording.
        var media = Write("video", video ??
            "\0\0\0\u0010ftypisom0000\0\0\0\u0009moovx\0\0\0\u0009mdatx"u8.ToArray(), Guid.NewGuid());
        var body = System.Text.Json.Nodes.JsonObject.Create(Summary)!;
        body["recording"] = JsonSerializer.SerializeToNode(new { status = "pending", videoSha256 = media.Sha256 });
        Summary = JsonSerializer.SerializeToElement(body);
        Timeline = new(1, Guid.NewGuid(), Identity, PlaytestAsset.From(media), 64, 48, 1, 1000,
            [new(0, 0, 0), new(1, 40, 40500), new(2, 120, null, true), new(3, 160, 160000)]);
        var reference = PlaytestAsset.From(WriteJson("timeline", Timeline, Timeline.ArtifactId));
        Actions = new(1, Guid.NewGuid(), Identity,
            [new("a1", 39100, "action", "open-menu"), new("e1", 42000, "event", "menu-open")], reference);
        States = new(1, Guid.NewGuid(), Identity,
            [new("s1", 41000, new Dictionary<string, JsonElement> { ["menuOpen"] = JsonSerializer.SerializeToElement(true) })], reference);
        WriteJson("actions", Actions, Actions.ArtifactId);
        WriteJson("states", States, States.ArtifactId);
    }

    internal string PathOf(string path) => Path.Combine(Report.DirectoryPath, path);
    internal ArtifactReference WriteJson(string role, object value, Guid? id = null) =>
        Write(role, JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web), id);

    internal ArtifactReference Write(string role, byte[] bytes, Guid? id = null)
    {
        var path = role == "video" ? "recording.mp4" : role + ".json";
        File.WriteAllBytes(PathOf(path), bytes);
        var reference = new ArtifactReference(Identity.RunId, "playtest-" + role, path, bytes.Length,
            Convert.ToHexStringLower(SHA256.HashData(bytes))) { ArtifactId = id };
        Files.RemoveAll(f => f.Kind == reference.Kind);
        Files.Add(reference);
        return reference;
    }

    internal PlaytestApproval[] Approvals => Files.Where(a => a.ArtifactId != null)
        .Select(a => new PlaytestApproval(a.Kind, a.ArtifactId!.Value, a.Bytes, a.Sha256)).ToArray();

    internal void Manifest() => File.WriteAllBytes(PathOf("artifacts.json"),
        JsonSerializer.SerializeToUtf8Bytes(Files, JsonSerializerOptions.Web));

    internal Task SaveAsync()
    {
        Manifest();
        return Report.SavePlaytestAsync(Envelope);
    }
}
