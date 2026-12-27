using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Reporting;
using Gua.Reporting.Cloud;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed partial class RunnerClientTests
{
    // Shared with gua-cloud@2d990d66 docs/playtest-example/run.json.
    private (PlaytestFixture Fixture, JsonObject Body) Treasure(bool recording)
    {
        var body = JsonNode.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "treasure-run.json")))!.AsObject();
        var f = new PlaytestFixture(locks.FullName, identityOverride: new("treasure-01", "treasure", "v1",
            new string('a', 64), "build-47", new string('b', 64), new string('c', 64)));
        f.WriteJson("result", body["result"]!);
        if (recording)
        {
            // Cover the treasure Scenario's measured reaches and keep the unselected tracks linked.
            f.Timeline = f.Timeline with { Frames = [new(0, 0, 0), new(1, 43_000, 43_000_000),
                new(2, 201_000, 201_000_000), new(3, 222_000, 222_000_000)] };
            var index = PlaytestAsset.From(f.WriteJson("timeline", f.Timeline, f.Timeline.ArtifactId));
            f.WriteJson("actions", f.Actions with { Timeline = index }, f.Actions.ArtifactId);
            f.WriteJson("states", f.States with { Timeline = index }, f.States.ArtifactId);
            body["recording"] = JsonNode.Parse(f.Summary.GetProperty("recording").GetRawText());
        }
        else f.Files.RemoveAll(a => a.ArtifactId.HasValue);
        return (f, body);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ApprovedTreasureProgressSurvivesRetryAndOnlySharedReachesEnterTimeline(bool recording, bool display)
    {
        var (f, body) = Treasure(recording);
        var progress = body["playtestProgress"]!.AsObject();
        if (!display)
        {
            progress.Remove("scenario");
            progress.Remove("goal");
            foreach (var point in progress["checkpoints"]!.AsArray())
            {
                point!.AsObject().Remove("name");
                point.AsObject().Remove("description");
            }
        }
        await f.SaveAsync();
        var original = File.ReadAllBytes(f.PathOf("result.json"));
        var runId = f.Identity.RunId;
        int posts = 0, puts = 0;
        var timelineId = Guid.NewGuid();
        using var client = Client(RunnerPermissions.SubmitRuns, async request =>
        {
            var path = request.RequestUri!.Segments.Last();
            if (path == "token") return Grant("runs:write");
            if (path == "complete") return new(HttpStatusCode.NoContent);
            var data = await request.Content!.ReadFromJsonAsync<JsonElement>();
            if (path == "runs")
            {
                Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(body), data));
                if (++posts == 1) return new(HttpStatusCode.BadRequest);
                return Json(new { runId });
            }
            Assert.True(recording);
            if (path == "artifacts")
                return data.GetProperty("kind").GetString() == "video"
                    ? Json(new { state = "ready", id = Guid.NewGuid() })
                    : Json(new { state = "reserved", id = timelineId, uploadToken = "upload" });
            if (path == timelineId.ToString())
            {
                var observations = data.GetProperty("observations").EnumerateArray().ToArray();
                Assert.Equal(new[] { "chest-a", "chest-c", "chest-a" }, observations.Select(x => x.GetProperty("name").GetString()));
                Assert.Equal(new[] { "a.1", "c.1", "a.2" }, observations.Select(x => x.GetProperty("syncKey").GetString()));
                Assert.Equal(new long[] { 43000000, 201000000, 222000000 }, observations.Select(x => x.GetProperty("runUs").GetInt64()));
                Assert.All(observations, x => Assert.Equal("checkpoint", x.GetProperty("kind").GetString()));
                puts++;
                return new(HttpStatusCode.NoContent);
            }
            Assert.Equal("recording", path);
            return Json(new { runId }, HttpStatusCode.Created);
        });
        RunOutbox Open() => new(locks.FullName, locks.FullName);
        await Open().PreparePlaytestSummaryAsync(JsonSerializer.SerializeToElement(body), client.RegistrationKey, "consent");
        await Assert.ThrowsAsync<HttpRequestException>(() => Open().SendSummaryAsync(runId, client, PermitSummary));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open().SendSummaryAsync(runId, client,
            (_, _, _) => Task.FromResult<IAsyncDisposable?>(null)));
        Assert.Equal(1, posts);
        await Open().SendSummaryAsync(runId, client, PermitSummary);
        if (recording)
        {
            await Open().PrepareReviewedPlaytestAsync(runId, client.RegistrationKey, "files", f.Approvals[..2]);
            await Open().SendPlaytestEvidenceAsync(runId, client, (_, _) => Task.FromResult<IAsyncDisposable?>(new MemoryStream()));
        }
        Assert.Equal(recording ? 1 : 0, puts);
        Assert.Equal(original, File.ReadAllBytes(f.PathOf("result.json")));
    }

    [Fact]
    public async Task LocalProgressKeepsInitialUnknownAndOmittedHistoryWithoutSharing()
    {
        var (f, body) = Treasure(false);
        await f.SaveAsync();
        var progress = body["playtestProgress"]!;
        var points = progress["checkpoints"]!.AsArray();
        points.Add(new { id = "start", order = 4, status = "initial", initiallySatisfied = true,
            firstRunUs = 0, lastRunUs = 9, reachCount = 2, reaches = new[] { new { runUs = 0 } }, historyOmitted = true });
        foreach (var status in new[] { "not_evaluated", "indeterminate" })
            points.Add(new { id = status, order = points.Count + 1, status, initiallySatisfied = (bool?)null,
                firstRunUs = (long?)null, lastRunUs = (long?)null, reachCount = 0, reaches = Array.Empty<object>() });
        await f.Report.ValidatePlaytestProgressAsync(JsonSerializer.SerializeToElement(progress));
        Assert.Empty(new RunOutbox(locks.FullName).PendingSummaryIds("registration"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task LocalSnapshotPreservesUnsharedProgressAndAudioWithoutGrantingConsent(bool? hasAudio)
    {
        var (f, body) = Treasure(true);
        f.Files.RemoveAll(a => a.Kind is PlaytestEvidence.ActionsKind or PlaytestEvidence.StatesKind);
        f.WriteJson("timeline", f.Timeline with { HasAudio = hasAudio }, f.Timeline.ArtifactId);
        await f.SaveAsync();
        var progress = body["playtestProgress"]!;
        progress["approvedForSharing"] = false;
        progress["reviewedForSecrets"] = false;
        var json = JsonSerializer.SerializeToElement(progress);
        var snapshot = await f.Report.ReadPlaytestSnapshotAsync(json);
        Assert.Equal(f.Identity, snapshot.Identity);
        Assert.Equal(hasAudio, snapshot.Evidence!.Timeline!.HasAudio);
        Assert.Equal("宝箱A取得", snapshot.Progress!.Checkpoints[0].Name);
        var first = snapshot.Progress.Checkpoints[0].Reaches[0];
        Assert.Equal("open", first.Action!.Name);
        Assert.Equal("hasA", first.State!.Name);
        Assert.True(JsonElement.DeepEquals(json, JsonSerializer.SerializeToElement(snapshot.Progress, JsonSerializerOptions.Web)));
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Report.ValidatePlaytestProgressAsync(json));
        var queue = new RunOutbox(locks.FullName, locks.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            queue.PreparePlaytestSummaryAsync(JsonSerializer.SerializeToElement(body), "registration", "consent"));
        Assert.Empty(queue.PendingSummaryIds("registration"));
        Assert.Empty(queue.PendingPlaytestEvidenceIds("registration"));
        File.AppendAllText(f.PathOf("timeline.json"), " ");
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Report.ReadPlaytestSnapshotAsync(json));
    }

    [Fact]
    public async Task CountOnlyProjectionPreservesGapsWithoutInventingReachTimes()
    {
        var (f, body) = Treasure(false);
        await f.SaveAsync();
        var p = body["playtestProgress"]!;
        var points = p["checkpoints"]!.AsArray();
        points.RemoveAt(1);
        var point = points[0]!;
        point["historyOmitted"] = true;
        point["firstRunUs"] = point["lastRunUs"] = null;
        point["reaches"] = new JsonArray();
        var snapshot = await f.Report.ReadPlaytestSnapshotAsync(JsonSerializer.SerializeToElement(p));
        Assert.Null(snapshot.Evidence);
        Assert.Equal(f.Identity, snapshot.Identity);
        Assert.Equal(new[] { 1, 3 }, snapshot.Progress!.Checkpoints.Select(x => x.Order));
        var saved = snapshot.Progress.Checkpoints[0];
        Assert.True(saved.HistoryOmitted);
        Assert.Equal(2, saved.ReachCount);
        Assert.Null(saved.FirstRunUs);
        Assert.Empty(saved.Reaches);
        Assert.True(JsonNode.DeepEquals(p, JsonSerializer.SerializeToNode(snapshot.Progress, JsonSerializerOptions.Web)));
    }

    [Fact]
    public async Task LegacyRunWithoutIdentityStillOpensButCannotAcquireProgress()
    {
        var (f, body) = Treasure(false);
        f.WriteJson("run", new { f.Identity.RunId });
        await f.SaveAsync();
        var snapshot = await f.Report.ReadPlaytestSnapshotAsync();
        Assert.Null(snapshot.Identity);
        Assert.Null(snapshot.Progress);
        Assert.Null(snapshot.Evidence);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            f.Report.ReadPlaytestSnapshotAsync(JsonSerializer.SerializeToElement(body["playtestProgress"])));
    }

    [Fact]
    public async Task RejectPinnedBuildMismatchEvenWithoutRecording()
    {
        var (f, body) = Treasure(false);
        var identity = f.Identity with { BuildId = "sha256-" + new string('d', 64) };
        f.WriteJson("run", new { identity.RunId, identity });
        body["buildId"] = identity.BuildId;
        await f.SaveAsync();
        var queue = new RunOutbox(locks.FullName, locks.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            queue.PreparePlaytestSummaryAsync(JsonSerializer.SerializeToElement(body), "registration", "consent"));
        Assert.Empty(queue.PendingSummaryIds("registration"));
    }

    [Theory]
    [InlineData("build")]
    [InlineData("environment")]
    [InlineData("review")]
    [InlineData("private")]
    [InlineData("duplicate")]
    [InlineData("clock")]
    [InlineData("scenario")]
    [InlineData("consent")]
    [InlineData("count")]
    public async Task RejectInvalidCheckpointBeforeQueueing(string change)
    {
        var (f, body) = Treasure(false);
        await f.SaveAsync();
        var progress = body["playtestProgress"]!;
        var point = progress["checkpoints"]![0]!;
        switch (change)
        {
            case "build": body["buildId"] = "other"; break;
            case "environment": body["environmentSha256"] = new string('c', 64); break;
            case "review": progress["reviewedForSecrets"] = false; break;
            case "private": progress["goal"]!["objective"] = "private"; break;
            case "duplicate": point["reaches"]![1]!["syncKey"] = "a.1"; break;
            case "clock": point["reaches"]![0]!["state"]!["runUs"] = 43000001; break;
            case "scenario": progress["definitionVersion"] = "v2"; break;
            case "consent": progress["approvedForSharing"] = false; break;
            case "count": point["reachCount"] = 1; break;
        }
        var queue = new RunOutbox(locks.FullName, locks.FullName);
        var error = await Record.ExceptionAsync(() =>
            queue.PreparePlaytestSummaryAsync(JsonSerializer.SerializeToElement(body), "registration", "consent"));
        Assert.True(error is InvalidDataException or JsonException);
        Assert.Empty(queue.PendingSummaryIds("registration"));
    }
}
