using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.QA.Cli;
using Gua.QA.Cli.Analysis;
using Gua.Reporting;
using Gua.Reporting.Cloud;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed partial class RunnerClientTests
{
    private Settings HandoffSettings(string build, CloudSettings? cloud = null, string output = "cloud", bool declare = true)
    {
        var path = Path.Combine(locks.FullName, "gua-qa.json");
        var profile = new Profile(new Existing("game", "game", build),
            new("playtest", Path.GetFullPath("never-launched")), Guid.NewGuid(), output, DeclarePlaytestRecording: declare);
        var settings = new Settings(1, locks.FullName, locks.FullName, new() { ["game"] = profile },
            cloud ?? new("project", "runner", "https://cloud.example"));
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(settings, Settings.Json));
        return Settings.Read(path);
    }

    private string Approve(PlaytestCommand.Review review)
    {
        var path = Path.Combine(locks.FullName, "review.json");
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(review with
            { ApprovedForSharing = true, ReviewedForSecrets = true }, Settings.Json));
        return path;
    }

    // Mirrors the direct storage documents and both offline report responses from Playtest #99.
    private (PlaytestFixture Source, Settings Settings, string Prepared) Export(bool video = true,
        bool complete = true, long reach = 39100, bool includeProgress = true)
    {
        var f = new PlaytestFixture(Path.Combine(locks.FullName, "source"));
        var id = f.Identity;
        var runId = id.RunId;
        var manifestSha256 = new string('f', 64);
        var identity = new { id.ScenarioId, id.DefinitionVersion, id.ScenarioSha256, id.BuildId, id.EnvironmentSha256 };
        var cause = new { Phase = "Execution", Origin = "Condition", Reason = "GoalSatisfied" };
        f.WriteJson("run", new { kind = "playtestRunStorage", storageVersion = 1, runId, identity,
            startedAt = f.Envelope.StartedAt, objective = "private objective" });
        f.WriteJson("primary", new { kind = "playtestPrimaryStorage", storageVersion = 1, runId,
            result = new { status = "Passed", cause, exitCode = 0 }, observations = "private observation" });
        var reasons = complete ? Array.Empty<string>() : ["ArtifactFailed"];
        f.WriteJson("completion", new { kind = "playtestCompletionStorage", storageVersion = 1, runId,
            postProcessing = reasons.Select(reason => new { reason }), video = new { state = "Saved", sha256 = manifestSha256 } });
        f.WriteJson("result", new { kind = "result", schemaVersion = 1, runId, status = "Passed", cause.Phase,
            cause.Origin, cause.Reason, postProcessing = new { complete, reasons }, finishedAt = f.Envelope.FinishedAt });
        var progress = !includeProgress ? null : new PlaytestProgress(1, runId, id.ScenarioId, id.DefinitionVersion, id.ScenarioSha256, true, true,
            [new("menu", 1, "achieved", false, reach, reach, 1, [new(reach, video ? "menu.1" : null)], Name: "開始")]);
        var prepared = Path.Combine(locks.FullName, "prepared.json");
        if (video)
        {
            Directory.CreateDirectory(f.PathOf("video"));
            foreach (var asset in f.Files.Where(a => a.ArtifactId.HasValue).ToArray())
            {
                var path = "video/" + (asset.Kind == PlaytestEvidence.VideoKind ? "movie.mp4" : asset.Path);
                File.Copy(f.PathOf(asset.Path), f.PathOf(path));
                f.Files[f.Files.IndexOf(asset)] = asset with { Path = path };
            }
            f.Manifest();
            var approvalSha256 = PlaytestImport.Digest(JsonSerializer.SerializeToUtf8Bytes(new
            {
                artifactsSha256 = PlaytestImport.Digest(File.ReadAllBytes(f.PathOf("artifacts.json"))),
                manifestSha256, progress
            }, Settings.Json));
            File.WriteAllBytes(prepared, JsonSerializer.SerializeToUtf8Bytes(new
            {
                status = "CommandSucceeded", code = "PlaytestVideoPrepared",
                details = new { runId, approvalSha256, files = f.Files, playtestProgress = progress,
                    sharing = "PreparedForQA", transfer = "NotSent" }
            }, Settings.Json));
        }
        else File.WriteAllBytes(prepared, JsonSerializer.SerializeToUtf8Bytes(new
        {
            status = "CommandSucceeded", code = "PlaytestProgressPrepared", details = new { playtestProgress = progress }
        }, Settings.Json));
        return (f, HandoffSettings(id.BuildSha256), prepared);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task HandoffSendsOnlySelectedSummaryAndPreservesPrimary(bool video, bool progress, bool complete)
    {
        var (f, settings, prepared) = Export(video, complete);
        var original = File.ReadAllBytes(f.PathOf("result.json"));
        var envelope = await PlaytestImport.ImportAsync(settings, "game", f.Report.DirectoryPath, "Windows",
            video || progress ? prepared : null, default);
        var id = envelope.RunId;
        var directory = Path.Combine(locks.FullName, "runs", id);
        Assert.Equal(video ? 8 : 4, envelope.Artifacts.Count);
        Assert.Equal("passed", envelope.Status);
        Assert.Equal(complete ? 0 : 11, envelope.ExitCode);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(directory, "result.json")));
        Assert.False(File.Exists(f.PathOf("envelope.json")));
        Assert.Contains("LocalOnly", File.ReadAllText(Path.Combine(directory, "transfer.json")));
        Assert.False(Directory.Exists(Path.Combine(locks.FullName, "summary-outbox")));
        Assert.False(Directory.Exists(Path.Combine(locks.FullName, "playtest-evidence-outbox")));
        var review = await PlaytestCommand.PreviewAsync(settings, id, "ready", progress, false, false, false, default);
        Assert.False(review.ApprovedForSharing);
        Assert.False(review.ReviewedForSecrets);
        Assert.Empty(review.Artifacts);
        var calls = 0;
        using var client = Client(RunnerPermissions.SubmitRuns, async request =>
        {
            if (request.RequestUri!.Segments.Last() == "token") return Grant("runs:write");
            Assert.EndsWith("/runs", request.RequestUri.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(progress, body.TryGetProperty("playtestProgress", out var selected));
            if (progress) Assert.Equal("開始", selected.GetProperty("checkpoints")[0].GetProperty("name").GetString());
            Assert.False(body.TryGetProperty("recording", out _));
            Assert.Equal(complete, body.GetProperty("result").GetProperty("postProcessingComplete").GetBoolean());
            Assert.Equal(envelope.ExitCode, body.GetProperty("cli").GetProperty("exitCode").GetInt32());
            Assert.DoesNotContain("private", body.GetRawText());
            calls++;
            return Json(new { runId = id });
        });
        var file = Approve(review);
        await PlaytestCommand.DeliverAsync(settings, id, client, file, false, default);
        await PlaytestCommand.DeliverAsync(settings, id, client, file, true, default);
        Assert.Equal(1, calls);
        Assert.False(Directory.Exists(Path.Combine(locks.FullName, "playtest-evidence-outbox")));
        Assert.Contains("Submitted", File.ReadAllText(Path.Combine(directory, "transfer.json")));
        Assert.Equal(original, File.ReadAllBytes(f.PathOf("result.json")));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PlaytestImport.ImportAsync(settings, "game", f.Report.DirectoryPath, "Windows", prepared, default));
    }

    [Theory]
    [InlineData("gameExecutableSha256")]
    [InlineData("effectiveEnvironmentSha256")]
    public async Task HandoffRejectsConflictingEffectiveSettingsWithoutAVideo(string setting)
    {
        var (f, settings, _) = Export(video: false);
        var run = JsonNode.Parse(File.ReadAllBytes(f.PathOf("run.json")))!;
        run["settings"] = JsonSerializer.SerializeToNode(new[] { new { name = setting, value = new string('d', 64) } });
        f.WriteJson("run", run);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PlaytestImport.ImportAsync(settings, "game", f.Report.DirectoryPath, "Windows", null, default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(locks.FullName, "runs")));
    }

    [Fact]
    public async Task HandoffApiRejectsRawFieldsAndSensitiveObservationsBeforeQueueing()
    {
        var f = new PlaytestFixture(locks.FullName);
        var privateTrack = f.States with
        {
            Entries = [new("s1", 41000, new Dictionary<string, JsonElement>
                { ["value"] = JsonSerializer.SerializeToElement("sk-fixture-should-stay-local") })]
        };
        f.WriteJson("states", privateTrack, f.States.ArtifactId);
        await f.SaveAsync();
        var queue = new RunOutbox(locks.FullName, locks.FullName);
        Task Prepare(JsonElement body, PlaytestApproval[] approvals, string policy = "policy") =>
            queue.PreparePlaytestDeliveryAsync(body, "target", policy, approvals, false);
        foreach (var field in new string?[] { null, "result", "cli", "device" })
        {
            var body = JsonObject.Create(f.Summary)!;
            var target = field == null ? body : body[field]!.AsObject();
            target["debug"] = "private";
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                Prepare(JsonSerializer.SerializeToElement(body), f.Approvals[..2]));
        }
        var foreign = JsonObject.Create(f.Summary)!;
        foreign["result"]!["runId"] = "different-run";
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Prepare(JsonSerializer.SerializeToElement(foreign), f.Approvals[..2]));
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(f.Summary, f.Approvals[..2], "Bearer secret"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(f.Summary, f.Approvals));
        Assert.Empty(queue.PendingSummaryIds("target"));
        Assert.Empty(queue.PendingPlaytestEvidenceIds("target"));

        // The private track is still local and does not prevent an approved video-only transfer.
        await Prepare(f.Summary, f.Approvals[..2]);
        Assert.Equal(f.Identity.RunId, Assert.Single(queue.PendingPlaytestEvidenceIds("target")));
    }

    [Fact]
    public async Task HandoffRecoversAfterOnlyTheSummaryWasWritten()
    {
        var (f, settings, prepared) = Export(includeProgress: false);
        var id = (await PlaytestImport.ImportAsync(settings, "game", f.Report.DirectoryPath, "Windows", prepared, default)).RunId;
        var review = await PlaytestCommand.PreviewAsync(settings, id, "ready", false, true, false, false, default);
        Assert.False(review.Summary.TryGetProperty("playtestProgress", out _));
        var queue = new RunOutbox(locks.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            queue.PreparePlaytestDeliveryAsync(review.Summary, "target", "policy", [review.Artifacts[0]], false));
        Assert.Empty(queue.PendingSummaryIds("target"));
        Assert.Empty(queue.PendingPlaytestEvidenceIds("target"));

        await queue.PreparePlaytestSummaryAsync(review.Summary, "target", "policy");
        var restarted = new RunOutbox(locks.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            restarted.PreparePlaytestDeliveryAsync(review.Summary, "target", "new-policy", review.Artifacts, true));
        Assert.Empty(restarted.PendingPlaytestEvidenceIds("target"));
        await restarted.PreparePlaytestDeliveryAsync(review.Summary, "target", "policy", review.Artifacts, true);
        Assert.Equal(id, Assert.Single(restarted.PendingSummaryIds("target")));
        Assert.Equal(id, Assert.Single(restarted.PendingPlaytestEvidenceIds("target")));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("preview")]
    [InlineData("id")]
    [InlineData("selection")]
    [InlineData("digest")]
    [InlineData("inventory")]
    [InlineData("escape")]
    [InlineData("changed")]
    [InlineData("gap")]
    [InlineData("wrongBuild")]
    public async Task HandoffRejectsUnapprovedOrInconsistentSourcesAtomically(string change)
    {
        var (f, settings, prepared) = Export(reach: change == "gap" ? 100000 : 39100);
        var response = JsonNode.Parse(File.ReadAllBytes(prepared))!;
        var details = response["details"]!;
        switch (change)
        {
            case "preview": response["code"] = "PlaytestVideoPreview"; break;
            case "id": details["runId"] = "another"; break;
            case "selection": details["playtestProgress"]!["checkpoints"]![0]!["name"] = "差し替え"; break;
            case "digest": details["approvalSha256"] = new string('a', 64); break;
            case "inventory": details["files"]![0]!["bytes"] = 42; break;
            case "escape": f.Files[0] = f.Files[0] with { Path = "../outside.json" }; f.Manifest(); break;
            case "changed": File.AppendAllText(f.PathOf("video/states.json"), " "); break;
            case "wrongBuild": settings = HandoffSettings(new string('d', 64)); break;
        }
        File.WriteAllText(prepared, response.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => PlaytestImport.ImportAsync(settings, "game",
            f.Report.DirectoryPath, "Windows", change == "missing" ? null : prepared, default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(locks.FullName, "runs")));
        Assert.True(File.Exists(f.PathOf("result.json")));
    }

    [Theory]
    [InlineData("template")]
    [InlineData("differentCloud")]
    [InlineData("unexpectedField")]
    [InlineData("insideRun")]
    [InlineData("wrongFile")]
    [InlineData("progressChanged")]
    [InlineData("envelopeChanged")]
    [InlineData("recordingDisabled")]
    [InlineData("localOnly")]
    [InlineData("otherDevice")]
    [InlineData("otherBuild")]
    public async Task HandoffApprovalIsBoundToTheCurrentRunAndProfile(string change)
    {
        var (f, settings, prepared) = Export();
        var envelope = await PlaytestImport.ImportAsync(settings, "game", f.Report.DirectoryPath, "Windows", prepared, default);
        var id = envelope.RunId;
        var dir = Path.Combine(locks.FullName, "runs", id);
        var review = await PlaytestCommand.PreviewAsync(settings, id, "ready", true, true, false, true, default);
        var path = Approve(review);
        switch (change)
        {
            case "template": File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(review, Settings.Json)); break;
            case "differentCloud": Approve(review with { Cloud = review.Cloud with { Project = "other" } }); break;
            case "unexpectedField":
                var extra = JsonObject.Create(review.Summary)!;
                extra["objective"] = "private";
                Approve(review with { Summary = JsonSerializer.SerializeToElement(extra) });
                break;
            case "insideRun": path = Path.Combine(dir, "approved.json"); File.Copy(Approve(review), path); break;
            case "wrongFile":
                review.Artifacts[0] = review.Artifacts[0] with { ArtifactId = Guid.NewGuid() };
                Approve(review);
                break;
            case "progressChanged": File.AppendAllText(Path.Combine(dir, PlaytestImport.ProgressFile), " "); break;
            case "envelopeChanged": File.AppendAllText(Path.Combine(dir, "envelope.json"), " "); break;
            case "recordingDisabled": HandoffSettings(f.Identity.BuildSha256, declare: false); break;
            case "localOnly": HandoffSettings(f.Identity.BuildSha256, output: "local"); break;
            case "otherDevice": HandoffSettings(f.Identity.BuildSha256); break;
            case "otherBuild":
                var original = settings.Profiles["game"];
                var changed = original with { Source = ((Existing)original.Source) with { Sha256 = new string('d', 64) } };
                File.WriteAllBytes(settings.ConfigurationPath!, JsonSerializer.SerializeToUtf8Bytes(
                    settings with { Profiles = new() { ["game"] = changed } }, Settings.Json));
                break;
        }
        using var client = Client(RunnerPermissions.SubmitRuns, _ => throw new Exception("Unexpected HTTP request."));
        var failure = await Record.ExceptionAsync(() =>
            PlaytestCommand.DeliverAsync(settings, id, client, path, false, default));
        Assert.True(failure is UnauthorizedAccessException or InvalidDataException, failure?.ToString());
        var queue = new RunOutbox(locks.FullName);
        Assert.Empty(queue.PendingSummaryIds(client.RegistrationKey));
        Assert.Empty(queue.PendingPlaytestEvidenceIds(client.RegistrationKey));
        Assert.Contains("LocalOnly", File.ReadAllText(Path.Combine(dir, "transfer.json")));
    }

    [Fact]
    public async Task HandoffRetryRechecksApprovalAndDoesNotPublishAnUnselectedTrack()
    {
        var (f, settings, prepared) = Export();
        var id = (await PlaytestImport.ImportAsync(settings, "game", f.Report.DirectoryPath, "Windows", prepared, default)).RunId;
        var review = await PlaytestCommand.PreviewAsync(settings, id, "ready", true, true, true, false, default);
        var approval = Approve(review);
        var calls = 0;
        var summaries = new List<string>();
        var uploads = new List<string>();
        var links = new List<string>();
        var timelineId = Guid.NewGuid();
        using var client = Client(RunnerPermissions.SubmitRuns, async request =>
        {
            calls++;
            var segment = request.RequestUri!.Segments.Last();
            if (segment == "token") return Grant("runs:write");
            if (segment == "complete") return new(HttpStatusCode.NoContent);
            var data = await request.Content!.ReadFromJsonAsync<JsonElement>();
            if (segment == "runs")
            {
                summaries.Add(data.GetRawText());
                return summaries.Count == 1 ? new(HttpStatusCode.TooManyRequests) : Json(new { runId = id });
            }
            if (segment == "artifacts")
            {
                var kind = data.GetProperty("kind").GetString()!;
                uploads.Add(kind);
                return kind == "video" ? Json(new { state = "ready", id = Guid.NewGuid() }) :
                    Json(new { state = "reserved", id = timelineId, uploadToken = "upload" });
            }
            if (segment == timelineId.ToString())
            {
                var events = data.GetProperty("observations").EnumerateArray();
                Assert.Equal(new[] { "action", "checkpoint", "event" }, events.Select(v => v.GetProperty("kind").GetString()));
                Assert.DoesNotContain("menuOpen", data.GetRawText());
                return new(HttpStatusCode.NoContent);
            }
            Assert.Equal("recording", segment);
            links.Add(data.GetRawText());
            return Json(new { runId = links.Count == 1 ? "different-run" : id });
        });

        Task Deliver(bool retry = true) => PlaytestCommand.DeliverAsync(Settings.Read(settings.ConfigurationPath!),
            id, client, approval, retry, default);
        var queue = new RunOutbox(locks.FullName);
        await Assert.ThrowsAsync<HttpRequestException>(() => Deliver(false));
        Assert.Equal(id, Assert.Single(queue.PendingSummaryIds(client.RegistrationKey)));
        Assert.Equal(id, Assert.Single(queue.PendingPlaytestEvidenceIds(client.RegistrationKey)));
        var before = calls;
        File.Delete(approval);
        await Assert.ThrowsAsync<FileNotFoundException>(() => Deliver());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => PlaytestDelivery.SendSummaryAsync(settings, id, client, default));
        Approve(review);
        File.AppendAllText(approval, " ");
        await Assert.ThrowsAsync<InvalidDataException>(() => Deliver());
        Assert.Equal(before, calls);
        Approve(review);
        await Assert.ThrowsAsync<InvalidDataException>(() => Deliver());
        Assert.Empty(queue.PendingSummaryIds(client.RegistrationKey));
        Assert.Equal(id, Assert.Single(queue.PendingPlaytestEvidenceIds(client.RegistrationKey)));
        await Deliver();
        await Deliver();
        Assert.Empty(queue.PendingPlaytestEvidenceIds(client.RegistrationKey));
        Assert.Equal(2, summaries.Count);
        Assert.Equal(summaries[0], summaries[1]);
        Assert.Equal(new[] { "video", "timeline" }, uploads);
        Assert.Equal(2, links.Count);
        Assert.Equal(links[0], links[1]);
        foreach (var name in new[] { "summary-outbox", "playtest-evidence-outbox" })
        {
            var json = File.ReadAllText(Path.Combine(locks.FullName, name, id + ".json"));
            foreach (string text in new[] { "private", "menuOpen", "synthetic_registration", "Bearer", "review.json" })
                Assert.DoesNotContain(text, json);
        }
        Assert.Equal(File.ReadAllBytes(f.PathOf("result.json")),
            File.ReadAllBytes(Path.Combine(locks.FullName, "runs", id, "result.json")));
    }

    // Exercise the actual VideoSharing output, with a disposable loopback Worker and no stored credentials.
    [LocalWorkerIntegrationTests.WorkerFact("GUA_QA_PLAYTEST_PREPARED")]
    public async Task PlaytestWorkerRoundTrip()
    {
        string path = Environment.GetEnvironmentVariable("GUA_QA_WORKER_FIXTURE")!;
        var worker = JsonSerializer.Deserialize<LocalWorkerIntegrationTests.Fixture>(File.ReadAllBytes(path))!;
        using var client = LocalWorkerIntegrationTests.ConnectFixture(worker, RunnerPermissions.SubmitRuns, locks);
        var prepared = Environment.GetEnvironmentVariable("GUA_QA_PLAYTEST_PREPARED")!;
        var details = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(prepared)).GetProperty("details");
        var id = details.GetProperty("runId").GetString()!;
        Settings.CheckId(id);
        var directory = Path.Combine(Path.GetDirectoryName(prepared)!, id);
        var run = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(directory, "run.json")));
        var identity = run.GetProperty("identity");
        Assert.Equal("live.star", identity.GetProperty("scenarioId").GetString());
        var settings = HandoffSettings(identity.GetProperty("buildId").GetString()![7..],
            new(worker.Project, worker.Runner, worker.Origin));
        if (Environment.GetEnvironmentVariable("GUA_QA_PLAYTEST_PROGRESS") is { Length: > 0 } progressFile)
        {
            var progress = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(progressFile))
                .GetProperty("details").GetProperty("playtestProgress");
            var other = progress.GetProperty("runId").GetString()!;
            Settings.CheckId(other);
            Assert.Equal("live.star", progress.GetProperty("scenarioId").GetString());
            var source = Path.Combine(Path.GetDirectoryName(progressFile)!, "artifacts", other);
            var plain = await PlaytestImport.ImportAsync(settings, "game", source, "Windows", progressFile, default);
            Assert.Equal(4, plain.Artifacts.Count);
            var only = await PlaytestCommand.PreviewAsync(settings, other, "ready", true, false, false, false, default);
            await PlaytestCommand.DeliverAsync(settings, other, client, Approve(only), false, default);
        }
        var imported = await PlaytestImport.ImportAsync(settings, "game", directory, "Windows", prepared, default);
        Assert.Equal(id, imported.RunId);
        var selection = await PlaytestCommand.PreviewAsync(settings, id, "ready", true, true, true, true, default);
        var approval = Approve(selection);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            PlaytestCommand.DeliverAsync(settings, id, client, approval, false, default));
        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
        var queue = new RunOutbox(locks.FullName);
        Assert.Empty(queue.PendingSummaryIds(client.RegistrationKey));
        Assert.Equal(id, Assert.Single(queue.PendingPlaytestEvidenceIds(client.RegistrationKey)));
        for (var i = 0; i < 2; i++)
            await PlaytestCommand.DeliverAsync(Settings.Read(settings.ConfigurationPath!), id, client, approval, true, default);
        Assert.Empty(queue.PendingPlaytestEvidenceIds(client.RegistrationKey));
        Assert.Equal(File.ReadAllBytes(Path.Combine(directory, "result.json")),
            File.ReadAllBytes(Path.Combine(locks.FullName, "runs", id, "result.json")));
        if (Environment.GetEnvironmentVariable("GUA_QA_PLAYTEST_ANALYSIS") == "1")
        {
            var (analysis, hash) = await AnalysisJob.RunAsync(locks.FullName, id, null, Full, true,
                FakeByok, default, VideoProvider([]));
            Assert.True(analysis.Status is "completed" or "partial", analysis.Reason);
            var permission = ApproveAnalysis(settings, analysis, hash!);
            using var importer = LocalWorkerIntegrationTests.ConnectFixture(worker, RunnerPermissions.SubmitAnalyses, locks);
            Task Share(bool retry) => AnalysisDelivery.DeliverAsync(settings, id, analysis.AnalysisId, importer,
                permission, retry, null, default);
            var denied = await Assert.ThrowsAsync<HttpRequestException>(() => Share(false));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var lost = await Assert.ThrowsAsync<HttpRequestException>(() => Share(true));
            Assert.Equal(HttpStatusCode.BadGateway, lost.StatusCode);
            await Share(true);
            Assert.Empty(queue.PendingPlaytestEvidenceIds(client.RegistrationKey));
        }
    }
}
