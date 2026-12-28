using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Gua.Execution;
using Gua.Execution.Cloud;
using Gua.QA.Cli;
using Gua.Reporting;
using Gua.Reporting.Cloud;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed partial class RunnerClientTests
{
    [Theory]
    [InlineData("local", false, 0)]
    [InlineData("local", true, 0)]
    [InlineData("cloud", true, 0)]
    [InlineData("cloud", true, 11)]
    [InlineData("cloud", true, 3)]
    public async Task PlaytestAdapterResultSurvivesCliAndOnlyCurrentRunnerApprovalsAllowTransfer(
        string output, bool withMedia, int exit)
    {
        var f = new PlaytestFixture(Path.Combine(locks.FullName, "runs"));
        if (!withMedia) f.Files.RemoveAll(a => a.ArtifactId.HasValue);
        string runId = f.Identity.RunId;
        var status = exit == 3 ? "TimedOut" : "Passed";
        var reason = exit == 3 ? "MaxDuration" : "GoalSatisfied";
        var complete = exit != 11;
        if (exit != 0)
            f.WriteJson("result", new { runId, status, reason, origin = "Condition", postProcessing = new { complete } });
        f.Manifest();
        var original = File.ReadAllBytes(f.PathOf("result.json"));
        var cloud = new CloudSettings("project", "runner", "https://cloud.example");
        string config = Path.Combine(locks.FullName, "gua-qa.json");
        var device = Guid.NewGuid();
        string host = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        TestSpec adapter = exit == 0 ? new("playtest", host, ["--list-sdks"]) : OperatingSystem.IsWindows()
            ? new("playtest", Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                ["-NoProfile", "-NonInteractive", "-Command", $"exit {exit}"])
            : new("playtest", "/bin/sh", ["-c", $"exit {exit}"]);
        var profile = new Profile(new Existing("game", "game", f.Identity.BuildSha256),
            adapter, device, output, DeclarePlaytestRecording: true);
        void Configure(string mode, bool declare = true) => File.WriteAllBytes(config, JsonSerializer.SerializeToUtf8Bytes(
            new Settings(1, locks.FullName, locks.FullName, new() { ["desktop"] = profile with { Output = mode, DeclarePlaytestRecording = declare } }, cloud), Settings.Json));
        Configure(output);
        var settings = Settings.Read(config);
        bool offline = true;
        int summaries = 0, reservations = 0, associations = 0;
        using var client = Client(RunnerPermissions.SubmitRuns, async request =>
        {
            switch (request.RequestUri!.Segments.Last())
            {
                case "token": return Grant("runs:write");
                case "runs":
                    var summary = await request.Content!.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal(runId, summary.GetProperty("runId").GetString());
                    Assert.Equal(status, summary.GetProperty("result").GetProperty("status").GetString());
                    Assert.Equal(complete, summary.GetProperty("result").GetProperty("postProcessingComplete").GetBoolean());
                    Assert.Equal(exit, summary.GetProperty("cli").GetProperty("exitCode").GetInt32());
                    Assert.False(summary.TryGetProperty("artifacts", out _));
                    Assert.Equal(JsonValueKind.Null, summary.GetProperty("report").ValueKind);
                    summaries++;
                    if (offline) throw new HttpRequestException("Offline");
                    return Json(new { runId });
                case "artifacts":
                    reservations++;
                    if (offline) throw new HttpRequestException("Offline");
                    return Json(new { state = "ready", id = Guid.NewGuid() });
                case "recording": associations++; return Json(new { runId }, HttpStatusCode.Created);
                default: throw new InvalidOperationException();
            }
        });
        if (output == "cloud")
        {
            var summary = System.Text.Json.Nodes.JsonObject.Create(f.Summary)!;
            summary.Remove("recording");
            summary["result"] = JsonSerializer.SerializeToNode(new { runId, status, reason, origin = "Condition", postProcessingComplete = complete });
            summary["cli"] = JsonSerializer.SerializeToNode(new { runId, status, reason, exitCode = exit, postProcessingComplete = complete });
            summary["report"] = JsonSerializer.SerializeToNode(new { sha256 = f.Approvals[0].Sha256, bytes = f.Approvals[0].Bytes });
            File.WriteAllText(f.PathOf("cloud-run.json"), summary.ToJsonString());
        }
        var test = new ProfileTest(settings, "desktop", profile, client, false);
        await using var session = new LocalProcessDevice(device).Open();
        var context = new Gua.Execution.ExecutionContext(device, new(locks.FullName, "game", f.Identity.BuildSha256, null), session);
        var job = await test.ExecuteAsync(new JobAttempt(new JobAssignment("local", "local", "desktop"), runId), context, default);
        Assert.Equal(exit, job.ExitCode);
        var saved = await f.Report.ReadEnvelopeAsync();
        Assert.Equal(status.ToLowerInvariant(), saved.Status);
        Assert.Equal(exit, saved.ExitCode);
        Assert.Null(job.RegisteredRunId);
        Assert.Equal(original, File.ReadAllBytes(f.PathOf("result.json")));
        Assert.Equal(withMedia ? 8 : 4, (await f.Report.ReadEnvelopeAsync()).Artifacts.Count);
        if (output == "local")
        {
            Assert.Contains("LocalOnly", File.ReadAllText(f.PathOf("transfer.json")));
            Assert.Equal((0, 0, 0), (summaries, reservations, associations));
            return;
        }
        Assert.Contains("Failed", File.ReadAllText(f.PathOf("transfer.json")));
        Assert.Equal((1, 0, 0), (summaries, reservations, associations));
        Configure("local");
        offline = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => PlaytestDelivery.SendSummaryAsync(settings, runId, client, default));
        Configure("cloud", declare: false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => PlaytestDelivery.SendSummaryAsync(settings, runId, client, default));
        Configure("cloud");
        await PlaytestDelivery.SendSummaryAsync(settings, runId, client, default);
        Assert.Equal((2, 0, 0), (summaries, reservations, associations));
        var permission = new PlaytestDelivery.Permission(1, runId, cloud, "policy-1", true, f.Approvals);
        var path = Path.Combine(locks.FullName, "permission.json");
        void Save(PlaytestDelivery.Permission value) => File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, Settings.Json));
        Task Send(bool retry = false) => PlaytestDelivery.DeliverAsync(settings, runId, client, path, retry, default);
        Save(permission with { ReviewedForSecrets = false });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Send());
        Save(permission with { Cloud = cloud with { Project = "other" } });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Send());
        Save(permission);
        await Assert.ThrowsAsync<InvalidDataException>(() => PlaytestDelivery.DeliverAsync(settings, runId, client,
            f.PathOf("approval.json"), false, default));
        if (!OperatingSystem.IsWindows())
        {
            File.Copy(path, f.PathOf("approval.json"));
            var link = Directory.CreateSymbolicLink(Path.Combine(locks.FullName, "review-link"), f.Report.DirectoryPath);
            try
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => PlaytestDelivery.DeliverAsync(settings, runId, client,
                    Path.Combine(link.FullName, "approval.json"), false, default));
            }
            finally { link.Delete(); }
        }
        offline = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Send());
        offline = false;
        Save(permission with { PolicyKey = "policy-2" });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Send(true));
        Save(permission with { Artifacts = permission.Artifacts[..2] });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Send(true));
        Save(permission);
        Configure("local");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Send(true));
        Assert.Equal((2, 1, 0), (summaries, reservations, associations));
        Configure("cloud");
        await Send(true);
        Assert.Equal((2, 3, 1), (summaries, reservations, associations));
        Assert.Equal(original, File.ReadAllBytes(f.PathOf("result.json")));
        Assert.Contains("Submitted", File.ReadAllText(f.PathOf("transfer.json")));
    }

    [Fact]
    public async Task PlaytestHistoryWithoutRecordingAndMismatchedSummaryAreHandledIndependently()
    {
        var f = new PlaytestFixture(locks.FullName);
        f.Files.RemoveAll(a => a.Kind is PlaytestEvidence.VideoKind or PlaytestEvidence.TimelineKind);
        f.WriteJson("actions", f.Actions with { Timeline = null }, f.Actions.ArtifactId);
        f.WriteJson("states", f.States with { Timeline = null }, f.States.ArtifactId);
        await f.SaveAsync();
        var evidence = (await f.Report.ReadPlaytestEvidenceAsync())!;
        Assert.Null(evidence.Timeline);
        Assert.Equal(2, evidence.Actions!.Entries.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => evidence.AtFrame(0, 1));
        var queue = new RunOutbox(locks.FullName, locks.FullName);
        var mismatch = JsonSerializer.Deserialize<JsonElement>(f.Summary.GetRawText().Replace("build-42", "build-43"));
        await Assert.ThrowsAsync<InvalidDataException>(() => queue.PreparePlaytestSummaryAsync(mismatch, "registration", "policy"));
        Assert.Empty(queue.PendingSummaryIds("registration"));
        await Assert.ThrowsAsync<InvalidDataException>(() => queue.PreparePlaytestSummaryAsync(f.Summary, "registration", "policy"));
        var body = System.Text.Json.Nodes.JsonObject.Create(f.Summary)!;
        body.Remove("recording");
        await queue.PreparePlaytestSummaryAsync(JsonSerializer.SerializeToElement(body), "registration", "policy");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            queue.PrepareReviewedPlaytestAsync(f.Identity.RunId, "registration", "approval", [f.Approvals[0]]));
        Assert.Empty(queue.PendingPlaytestEvidenceIds("registration"));
        Assert.Equal(f.Identity.RunId, Assert.Single(queue.PendingSummaryIds("registration")));
    }
}
