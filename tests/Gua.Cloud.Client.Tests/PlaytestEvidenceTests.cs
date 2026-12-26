using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Reporting;
using Gua.Reporting.Cloud;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed partial class RunnerClientTests
{
    private static Task<IAsyncDisposable?> PermitSummary(JsonElement body, string key, CancellationToken token) =>
        Task.FromResult<IAsyncDisposable?>(new MemoryStream());

    [Fact]
    public async Task PlaytestLocalOnlyResolvesObservedFrameAndDoesNotGuessMissingSamples()
    {
        var f = new PlaytestFixture(locks.FullName);
        var result = File.ReadAllBytes(f.PathOf("result.json"));
        await f.SaveAsync();
        await f.Report.SaveTransferAsync(TransferStatus.LocalOnly);
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Report.ReadPreparedPlaytestAsync());
        var evidence = (await f.Report.ReadPlaytestEvidenceAsync())!;
        Assert.Equal(4, evidence.Artifacts.Count);
        Assert.Equal(40, evidence.AtFrame(1, 0).Frame.Pts);
        var position = evidence.AtFrame(1, 1500);
        Assert.Equal(new long[] { -1400, 1500 }, position.Actions.Select(a => a.OffsetUs));
        Assert.Equal("open-menu", position.Actions[0].Entry.Name);
        Assert.Equal(500, Assert.Single(position.States).OffsetUs);
        Assert.True(position.States[0].Entry.Values["menuOpen"].GetBoolean());
        Assert.Empty(evidence.AtFrame(1, 499).States);
        var gap = evidence.AtFrame(2, 1_000_000);
        Assert.Null(gap.Frame.RunUs);
        Assert.True(gap.Frame.GapBefore);
        Assert.Empty(gap.Actions);
        Assert.Empty(gap.States);
        Assert.Throws<ArgumentOutOfRangeException>(() => evidence.AtFrame(4, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => evidence.AtFrame(1, -1));
        Assert.Empty(new RunOutbox(locks.FullName).PendingPlaytestEvidenceIds("any"));
        Assert.Equal(result, File.ReadAllBytes(f.PathOf("result.json")));
        File.WriteAllText(f.PathOf("artifacts.json"), "[]");
        File.WriteAllBytes(f.PathOf("recording.mp4"), [1, 2, 3]);
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Report.ReadPlaytestEvidenceAsync());
    }

    [Theory]
    [InlineData("wrong-document")]
    [InlineData("wrong-run")]
    [InlineData("wrong-version")]
    [InlineData("wrong-build")]
    [InlineData("wrong-hash")]
    [InlineData("wrong-size")]
    [InlineData("wrong-id")]
    [InlineData("wrong-index")]
    [InlineData("wrong-order")]
    [InlineData("missing-video")]
    [InlineData("missing-index")]
    [InlineData("duplicate-id")]
    [InlineData("duplicate-kind")]
    [InlineData("bad-path")]
    [InlineData("tamper")]
    [InlineData("pts")]
    [InlineData("clock")]
    [InlineData("time-base")]
    [InlineData("raw-field")]
    [InlineData("raw-value")]
    [InlineData("null-reference")]
    [InlineData("build-digest")]
    [InlineData("unsafe-time")]
    [InlineData("duplicate-observation")]
    [InlineData("missing-clock-field")]
    public async Task InvalidPlaytestEvidenceIsRejectedBeforeQueueing(string change)
    {
        var f = new PlaytestFixture(locks.FullName);
        var timeline = f.Timeline;
        var video = timeline.Video;
        var id = f.Identity;
        var frames = timeline.Frames.ToArray();
        switch (change)
        {
            case "null-reference": f.Files[4] = null!; break;
            case "build-digest": timeline = timeline with { Identity = id with { BuildSha256 = new string('a', 64) } }; break;
            case "unsafe-time": frames[3] = frames[3] with { RunUs = 9_007_199_254_740_992 }; break;
            case "duplicate-observation":
                f.WriteJson("actions", f.Actions with { Entries = [f.Actions.Entries[0], f.Actions.Entries[0]] }, f.Actions.ArtifactId);
                break;
            case "missing-clock-field":
                var index = JsonNode.Parse(File.ReadAllBytes(f.PathOf("timeline.json")))!;
                index["frames"]![2]!.AsObject().Remove("runUs");
                f.WriteJson("timeline", index, timeline.ArtifactId);
                await Assert.ThrowsAsync<JsonException>(() => f.SaveAsync());
                await Assert.ThrowsAsync<JsonException>(() => f.Report.ReadPreparedPlaytestAsync());
                return;
            case "wrong-document": f.WriteJson("primary", new { runId = "other" }); break;
            case "wrong-run": timeline = timeline with { Identity = id with { RunId = "other" } }; break;
            case "wrong-version": timeline = timeline with { Identity = id with { DefinitionVersion = "v1" } }; break;
            case "wrong-build": timeline = timeline with { Identity = id with { BuildId = "build-43" } }; break;
            case "wrong-hash": timeline = timeline with { Video = video with { Sha256 = new string('0', 64) } }; break;
            case "wrong-size": timeline = timeline with { Video = video with { Bytes = video.Bytes + 1 } }; break;
            case "wrong-id": timeline = timeline with { Video = video with { ArtifactId = Guid.NewGuid() } }; break;
            case "wrong-index":
                f.WriteJson("states", f.States with { Timeline = f.States.Timeline! with { Sha256 = new string('d', 64) } }, f.States.ArtifactId);
                break;
            case "wrong-order": frames[2] = frames[2] with { Number = 3 }; break;
            case "missing-video": f.Files.RemoveAll(a => a.Kind == PlaytestEvidence.VideoKind); break;
            case "missing-index": f.Files.RemoveAll(a => a.Kind == PlaytestEvidence.TimelineKind); break;
            case "duplicate-id": f.Files[4] = f.Files[4] with { ArtifactId = f.Timeline.ArtifactId }; break;
            case "duplicate-kind": f.Files[4] = f.Files[4] with { Kind = PlaytestEvidence.StatesKind }; break;
            case "bad-path": f.Files[4] = f.Files[4] with { Path = "../recording.mp4" }; break;
            case "tamper": File.WriteAllText(f.PathOf("actions.json"), "[]"); break;
            case "pts": frames[2] = frames[2] with { Pts = 40 }; break;
            case "clock": frames[3] = frames[3] with { RunUs = 1 }; break;
            case "time-base": timeline = timeline with { TimeBaseDenominator = 0 }; break;
            case "raw-field":
                var actions = JsonNode.Parse(File.ReadAllBytes(f.PathOf("actions.json")))!;
                actions["entries"]![0]!["private"] = "secret";
                f.WriteJson("actions", actions, f.Actions.ArtifactId);
                await Assert.ThrowsAsync<JsonException>(() => f.SaveAsync());
                await Assert.ThrowsAsync<JsonException>(() => f.Report.ReadPreparedPlaytestAsync());
                return;
            case "raw-value":
                var states = JsonNode.Parse(File.ReadAllBytes(f.PathOf("states.json")))!;
                states["entries"]![0]!["values"]!["menuOpen"] = "file:///private";
                f.WriteJson("states", states, f.States.ArtifactId);
                break;
        }
        if (timeline != f.Timeline || !frames.SequenceEqual(timeline.Frames))
        {
            // Isolate index validation from the independent history hash check.
            f.Files.RemoveAll(a => a.Kind is PlaytestEvidence.ActionsKind or PlaytestEvidence.StatesKind);
            f.WriteJson("timeline", timeline with { Frames = frames }, timeline.ArtifactId);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => f.SaveAsync());
        // The handoff has no independent QA build digest until an envelope is created.
        if (change != "build-digest")
            await Assert.ThrowsAsync<InvalidDataException>(() => f.Report.ReadPreparedPlaytestAsync());
        Assert.False(File.Exists(f.PathOf("envelope.json")));
        Assert.True(File.Exists(f.PathOf("result.json")));
    }

    [Fact]
    public async Task PreparedRecordingRejectsAMismatchedPinnedBuild()
    {
        var identity = new PlaytestIdentity("handed-off", "menu", "v2", new string('a', 64),
            "sha256-" + new string('d', 64), new string('b', 64), new string('c', 64));
        var f = new PlaytestFixture(locks.FullName, identityOverride: identity);
        f.Manifest();
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Report.ReadPreparedPlaytestAsync());
        Assert.False(File.Exists(f.PathOf("envelope.json")));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("commit")]
    [InlineData("withheld")]
    public async Task RecordingRequiresMatchingDeclarationBeforeTransfer(string change)
    {
        var f = new PlaytestFixture(locks.FullName);
        await f.SaveAsync();
        var queue = new RunOutbox(locks.FullName, locks.FullName);
        var summary = JsonObject.Create(f.Summary)!;
        if (change == "withheld")
        {
            summary["recording"] = new JsonObject { ["status"] = "withheld" };
            await queue.PreparePlaytestSummaryAsync(JsonSerializer.SerializeToElement(summary), "registration", "run");
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                queue.PrepareReviewedPlaytestAsync(f.Identity.RunId, "registration", "files", f.Approvals));
            Assert.Single(queue.PendingSummaryIds("registration"));
        }
        else
        {
            if (change == "hash") summary["recording"]!["videoSha256"] = new string('a', 64);
            else summary["commitSha"] = new string('f', 40);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                queue.PreparePlaytestSummaryAsync(JsonSerializer.SerializeToElement(summary), "registration", "run"));
            Assert.Empty(queue.PendingSummaryIds("registration"));
        }
        Assert.Empty(queue.PendingPlaytestEvidenceIds("registration"));
    }

    [Fact]
    public async Task PlaytestSummaryIsIndependentOfRecordingAndUnapprovedStateRemainsLocal()
    {
        var f = new PlaytestFixture(locks.FullName);
        await f.SaveAsync();
        var runId = f.Identity.RunId;
        var queue = new RunOutbox(locks.FullName, locks.FullName);
        var requests = new List<string>();
        using var client = Client(RunnerPermissions.SubmitRuns, async request =>
        {
            if (request.RequestUri!.Segments.Last() == "token") return Grant("runs:write");
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>();
            requests.Add(body.GetRawText());
            if (request.RequestUri.Segments.Last() == "runs") return Json(new { runId });
            if (request.RequestUri.Segments.Last() == "artifacts") return Json(new { state = "ready", id = Guid.NewGuid() });
            Assert.EndsWith("/recording", request.RequestUri.AbsolutePath);
            return Json(new { runId }, HttpStatusCode.Created);
        });
        queue.PrepareSummary(f.Summary, client.RegistrationKey, "summary");
        await queue.SendSummaryAsync(runId, client, PermitSummary);
        Assert.Single(requests);
        Assert.DoesNotContain("playtest-", requests[0]);
        Assert.Empty(queue.PendingPlaytestEvidenceIds(client.RegistrationKey));
        Task Prepare(params PlaytestApproval[] selection) =>
            queue.PrepareReviewedPlaytestAsync(runId, client.RegistrationKey, "review-1", selection);
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare());
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(f.Approvals[0]));
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(f.Approvals[1]));
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(f.Approvals[0], f.Approvals[1] with { ArtifactId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(f.Approvals[0], f.Approvals[1] with { Sha256 = new string('0', 64) }));
        await Prepare(f.Approvals[..3]);
        await queue.SendPlaytestEvidenceAsync(runId, client, (permission, _) =>
        {
            Assert.Equal(3, permission.Artifacts.Count);
            Assert.DoesNotContain(permission.Artifacts, a => a.Kind == PlaytestEvidence.StatesKind);
            return Task.FromResult<IAsyncDisposable?>(new MemoryStream());
        });
        Assert.Equal(4, requests.Count);
        Assert.DoesNotContain("private", string.Join("", requests));
        Assert.DoesNotContain(f.Approvals[^1].Sha256, string.Join("", requests));
        Assert.DoesNotContain("states", string.Join("", requests));
        Assert.DoesNotContain("recording.mp4", string.Join("", requests));
        Assert.DoesNotContain("review-1", string.Join("", requests));
    }

    [Fact]
    public async Task OversizedRecordingStaysLocalAndDoesNotBlockTheSummary()
    {
        var f = new PlaytestFixture(locks.FullName);
        var runId = f.Identity.RunId;
        var original = File.ReadAllBytes(f.PathOf("result.json"));
        var video = f.Files.Single(a => a.Kind == PlaytestEvidence.VideoKind);
        using (var stream = File.Open(f.PathOf(video.Path), FileMode.Open, FileAccess.ReadWrite))
        {
            stream.SetLength(ArtifactContent.MaxBytes("video") + 1L);
            video = video with { Bytes = stream.Length, Sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream)) };
        }
        f.Files.RemoveAll(a => a.ArtifactId.HasValue);
        f.Files.Add(video);
        f.WriteJson("timeline", f.Timeline with { Video = PlaytestAsset.From(video) }, f.Timeline.ArtifactId);
        await f.SaveAsync();
        var queue = new RunOutbox(locks.FullName, locks.FullName);
        var summary = JsonObject.Create(f.Summary)!;
        summary.Remove("recording");
        await queue.PreparePlaytestSummaryAsync(JsonSerializer.SerializeToElement(summary), "registration", "summary");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            queue.PrepareReviewedPlaytestAsync(runId, "registration", "review-1", f.Approvals));
        Assert.Empty(queue.PendingPlaytestEvidenceIds("registration"));
        Assert.Equal(runId, Assert.Single(queue.PendingSummaryIds("registration")));
        Assert.Equal(original, File.ReadAllBytes(f.PathOf("result.json")));
    }

    [Fact]
    public async Task CancelledVideoPutResumesWithSameIndexAndRequiresConsentBeforeAssociation()
    {
        var f = new PlaytestFixture(locks.FullName);
        await f.SaveAsync();
        var original = File.ReadAllBytes(f.PathOf("result.json"));
        var runId = f.Identity.RunId;
        using var stop = new CancellationTokenSource();
        var index = Guid.NewGuid();
        var video = Guid.NewGuid();
        bool allow = true;
        int reservations = 0, uploads = 0, completions = 0, associations = 0;
        using var client = Client(RunnerPermissions.SubmitRuns, async request =>
        {
            var part = request.RequestUri!.Segments.Last();
            if (part == "token") return Grant("runs:write");
            if (part == "runs") return Json(new { runId });
            if (part == "artifacts")
            {
                var data = await request.Content!.ReadFromJsonAsync<JsonElement>();
                reservations++;
                if (data.GetProperty("kind").GetString() == "timeline")
                {
                    allow = false;
                    return Json(new { state = "ready", id = index });
                }
                Assert.Equal("video", data.GetProperty("kind").GetString());
                Assert.Equal(f.Timeline.Video.Sha256, data.GetProperty("sha256").GetString());
                return Json(new { state = uploads == 0 ? "reserved" : "writing", id = video, uploadToken = "upload" });
            }
            if (part == video.ToString())
            {
                Assert.Equal(File.ReadAllBytes(f.PathOf("recording.mp4")), await request.Content!.ReadAsByteArrayAsync());
                uploads++;
                stop.Cancel();
                throw new OperationCanceledException(stop.Token);
            }
            if (part == "complete")
            {
                Assert.EndsWith($"/{video}/complete", request.RequestUri.AbsolutePath);
                completions++;
                allow = false;
                return new(HttpStatusCode.NoContent);
            }
            Assert.Equal("recording", part);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(index, body.GetProperty("timeline").GetProperty("id").GetGuid());
            Assert.Equal(video, body.GetProperty("video").GetProperty("id").GetGuid());
            associations++;
            return Json(new { runId }, HttpStatusCode.Created);
        });
        RunOutbox Open() => new(locks.FullName, locks.FullName);
        await Open().PreparePlaytestSummaryAsync(f.Summary, client.RegistrationKey, "summary");
        await Open().SendSummaryAsync(runId, client, PermitSummary);
        await Open().PrepareReviewedPlaytestAsync(runId, client.RegistrationKey, "review", f.Approvals[..2]);
        Task Send(CancellationToken token = default) => Open().SendPlaytestEvidenceAsync(runId, client,
            (_, _) => Task.FromResult<IAsyncDisposable?>(allow ? new MemoryStream() : null), token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(stop.Token));
        Assert.Equal(runId, Assert.Single(Open().PendingPlaytestEvidenceIds(client.RegistrationKey)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Send());
        Assert.Equal((2, 1, 1, 0), (reservations, uploads, completions, associations));
        allow = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Send());
        Assert.Equal((3, 1, 1, 0), (reservations, uploads, completions, associations));
        allow = true;
        await Send();
        Assert.Equal((3, 1, 1, 1), (reservations, uploads, completions, associations));
        Assert.Equal(original, File.ReadAllBytes(f.PathOf("result.json")));
    }

    [Fact]
    public async Task PlaytestVfrRoundTripResumesAcrossQuotaRevocationAndLostAssociation()
    {
        var fixture = Environment.GetEnvironmentVariable("GUA_QA_VFR_FIXTURE");
        var f = new PlaytestFixture(locks.FullName,
            fixture == null ? null : File.ReadAllBytes(Path.Combine(fixture, "numbered.mp4")));
        await f.SaveAsync();
        var runId = f.Identity.RunId;
        var original = File.ReadAllBytes(f.PathOf("result.json"));
        var saved = File.ReadAllBytes(f.PathOf("envelope.json"));
        var ids = new Dictionary<string, Guid>();
        var files = new Dictionary<Guid, byte[]>();
        var completed = new HashSet<Guid>();
        bool quota = true;
        bool consent = true;
        int requests = 0;
        var associations = new List<byte[]>();
        MemoryStream? lease = null;
        using var client = Client(RunnerPermissions.SubmitRuns, async request =>
        {
            requests++;
            var segment = request.RequestUri!.Segments.Last();
            if (segment == "token") return Grant("runs:write");
            if (segment == "runs") return Json(new { runId });
            Assert.True(lease?.CanRead);
            if (segment == "artifacts")
            {
                var reservation = await request.Content!.ReadFromJsonAsync<JsonElement>();
                Assert.True(reservation.GetProperty("reviewedForSecrets").GetBoolean());
                Assert.True(reservation.GetProperty("approvedForSharing").GetBoolean());
                Assert.Equal(runId, reservation.GetProperty("runId").GetString());
                var kind = reservation.GetProperty("kind").GetString()!;
                if (quota && ids.Count == 1) return new(HttpStatusCode.TooManyRequests);
                var id = Guid.NewGuid();
                ids.Add(kind, id);
                return Json(new { state = "reserved", id, uploadToken = "upload" });
            }
            if (segment == "complete")
            {
                var id = Guid.Parse(request.RequestUri.Segments[^2].TrimEnd('/'));
                Assert.True(files.ContainsKey(id));
                Assert.True(completed.Add(id));
                return new(HttpStatusCode.NoContent);
            }
            if (segment == "recording")
            {
                Assert.Equal(HttpMethod.Put, request.Method);
                Assert.EndsWith($"/runs/{runId}/recording", request.RequestUri.AbsolutePath);
                associations.Add(await request.Content!.ReadAsByteArrayAsync());
                if (associations.Count == 1) throw new HttpRequestException("Lost confirmation.");
                return Json(new { runId });
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            var upload = Guid.Parse(segment);
            Assert.Equal("upload", request.Headers.Authorization!.Parameter);
            Assert.Equal(ids.GetValueOrDefault("video") == upload ? "video/mp4" : "application/json", request.Content!.Headers.ContentType!.MediaType);
            files.Add(upload, await request.Content.ReadAsByteArrayAsync());
            return new(HttpStatusCode.NoContent);
        });
        RunOutbox Open() => new(locks.FullName, locks.FullName);
        Task<IAsyncDisposable?> Authorize(PlaytestSharingRequest selection, CancellationToken token)
        {
            Assert.Equal("review-1", selection.PolicyKey);
            Assert.Equal(f.Identity, selection.Identity);
            return Task.FromResult<IAsyncDisposable?>(consent ? lease = new MemoryStream() : null);
        }
        Task Send() => Open().SendPlaytestEvidenceAsync(runId, client, Authorize);
        Open().PrepareSummary(f.Summary, client.RegistrationKey, "summary");
        await Open().PrepareReviewedPlaytestAsync(runId, client.RegistrationKey, "review-1", f.Approvals);
        await Assert.ThrowsAsync<InvalidDataException>(Send);
        Assert.Equal(0, requests);
        await Open().SendSummaryAsync(runId, client, PermitSummary);
        var transfer = File.ReadAllBytes(f.PathOf("transfer.json"));
        var failed = await Assert.ThrowsAsync<HttpRequestException>(Send);
        Assert.Equal(HttpStatusCode.TooManyRequests, failed.StatusCode);
        Assert.Single(completed);
        Assert.False(lease?.CanRead);
        Assert.Equal(runId, Assert.Single(Open().PendingPlaytestEvidenceIds(client.RegistrationKey)));
        quota = false;
        consent = false;
        var earlier = requests;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Send);
        using var other = new RunnerCloudClient(endpoint, "another", RunnerPermissions.SubmitRuns, new Source(),
            new Handler(_ => throw new InvalidOperationException("Unexpected request")), locks.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() => Open().SendPlaytestEvidenceAsync(runId, other, Authorize));
        Assert.Empty(Open().PendingPlaytestEvidenceIds(other.RegistrationKey));
        consent = true;
        var movie = File.ReadAllBytes(f.PathOf("recording.mp4"));
        File.WriteAllBytes(f.PathOf("recording.mp4"), new byte[movie.Length]);
        await Assert.ThrowsAsync<InvalidDataException>(Send);
        Assert.Equal(earlier, requests);
        File.WriteAllBytes(f.PathOf("recording.mp4"), movie);
        await Assert.ThrowsAsync<HttpRequestException>(Send);
        await Send();
        earlier = requests;
        await Send();
        Assert.Equal(earlier, requests);
        Assert.Equal(2, completed.Count);
        Assert.Equal(2, associations.Count);
        Assert.Equal(associations[0], associations[1]);
        Assert.Empty(Open().PendingPlaytestEvidenceIds(client.RegistrationKey));
        using var json = JsonDocument.Parse(associations[1]);
        var manifest = json.RootElement;
        Assert.True(manifest.GetProperty("approvedForSharing").GetBoolean());
        Assert.True(manifest.GetProperty("reviewedForSecrets").GetBoolean());
        foreach (var kind in new[] { "video", "timeline" })
        {
            var asset = manifest.GetProperty(kind);
            var id = asset.GetProperty("id").GetGuid();
            Assert.Equal(ids[kind], id);
            Assert.Contains(id, completed);
            Assert.Equal(files[id].LongLength, asset.GetProperty("bytes").GetInt64());
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(files[id])), asset.GetProperty("sha256").GetString());
        }
        var timeline = JsonSerializer.Deserialize<JsonElement>(files[ids["timeline"]]);
        Assert.Equal(manifest.GetProperty("video").GetRawText(), timeline.GetProperty("video").GetRawText());
        Assert.Equal(movie, files[ids["video"]]);
        Assert.Equal(40000, timeline.GetProperty("frames")[1].GetProperty("ptsUs").GetInt64());
        var observations = timeline.GetProperty("observations");
        Assert.Equal("open-menu", observations[0].GetProperty("name").GetString());
        Assert.True(observations[1].GetProperty("value").GetBoolean());
        Assert.Equal(original, File.ReadAllBytes(f.PathOf("result.json")));
        Assert.Equal(saved, File.ReadAllBytes(f.PathOf("envelope.json")));
        Assert.Equal(transfer, File.ReadAllBytes(f.PathOf("transfer.json")));
        if (fixture != null)
        {
            await VerifyAnalysisVfrAsync(movie);
            void Export(string name, byte[] data)
            {
                using var file = File.Open(Path.Combine(fixture, name), FileMode.CreateNew, FileAccess.Write);
                file.Write(data);
            }
            Export("summary.json", JsonSerializer.SerializeToUtf8Bytes(f.Summary));
            Export("association.json", associations[1]);
            foreach (var (kind, id) in ids)
                Export(kind == "video" ? "received.mp4" : kind + ".json", files[id]);
        }
    }
}
