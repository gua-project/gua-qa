using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Gua.QA.Cli;
using Gua.QA.Cli.Analysis;
using Gua.Reporting;
using Gua.Reporting.Cloud;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed partial class RunnerClientTests
{
    private Settings AnalysisSettings(CloudSettings? cloud = null)
    {
        var config = Path.Combine(locks.FullName, "gua-qa.json");
        var profile = new Profile(new Existing("app", "app", new string('c', 64)),
            new("ui", Executable: Path.GetFullPath("adapter")), Guid.NewGuid());
        var settings = new Settings(1, locks.FullName, locks.FullName, new() { ["desktop"] = profile },
            cloud ?? new("project", "runner", "https://cloud.example"));
        File.WriteAllBytes(config, JsonSerializer.SerializeToUtf8Bytes(settings, Settings.Json));
        return Settings.Read(config);
    }

    private string ApproveAnalysis(Settings settings, AnalysisResult result, string hash)
    {
        var path = Path.Combine(locks.FullName, "analysis-approval.json");
        var approval = new AnalysisDelivery.Approval(1, result.RunId, result.AnalysisId, hash, settings.Cloud!, true, true);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(approval, Settings.Json));
        return path;
    }

    private async Task PublishImage(ReportEnvelope envelope, RunnerCloudClient reports)
    {
        var box = new RunOutbox(locks.FullName);
        box.PrepareQa(ProfileTest.QaRunV2(envelope), reports.RegistrationKey);
        await new ArtifactOutbox(locks.FullName, reports).SendReviewedAsync(envelope.RunId, "image", envelope.Artifacts[0].Sha256);
        await box.SendQaAsync(envelope.RunId, reports, false, default);
    }

    private async Task<(Settings Settings, AnalysisResult Result, string Approval)> ReviewedImage()
    {
        var settings = AnalysisSettings();
        var (_, envelope) = await ImageRun();
        using var reports = Client(RunnerPermissions.SubmitRuns, request =>
            Task.FromResult(request.RequestUri!.Segments.Last() switch
            {
                "token" => Grant("runs:write"),
                "artifacts" => Json(new { id = Guid.NewGuid(), state = "ready" }),
                "runs" => Json(new { runId = envelope.RunId }),
                _ => throw new InvalidOperationException()
            }));
        await PublishImage(envelope, reports);
        var (result, hash) = await AnalysisJob.RunAsync(locks.FullName, envelope.RunId, null, Full, true, FakeByok,
            default, new Handler(_ => Task.FromResult(Answer(Still()))));
        return (settings, result, ApproveAnalysis(settings, result, hash!));
    }

    [LocalWorkerIntegrationTests.WorkerFact]
    public async Task AnalysisWorkerRoundTrip()
    {
        var path = Environment.GetEnvironmentVariable("GUA_QA_WORKER_FIXTURE")!;
        var f = JsonSerializer.Deserialize<LocalWorkerIntegrationTests.Fixture>(File.ReadAllBytes(path))!;
        using var reports = LocalWorkerIntegrationTests.ConnectFixture(f, RunnerPermissions.SubmitRuns, locks);
        using var importer = LocalWorkerIntegrationTests.ConnectFixture(f, RunnerPermissions.SubmitAnalyses, locks);
        var settings = AnalysisSettings(new(f.Project, f.Runner, f.Origin));
        var box = new RunOutbox(locks.FullName);
        async Task Share(string id, string? baseline, HttpMessageHandler provider)
        {
            var (result, hash) = await AnalysisJob.RunAsync(locks.FullName, id, baseline, Full with { Audio = true },
                true, FakeByok, default, provider);
            Assert.True(result.Status == "completed", result.Reason);
            var approval = ApproveAnalysis(settings, result, hash!);
            Task Send(bool retry) => AnalysisDelivery.DeliverAsync(settings, id, result.AnalysisId, importer, approval,
                retry, null, default);
            var lost = await Assert.ThrowsAsync<HttpRequestException>(() => Send(false));
            Assert.Equal(HttpStatusCode.BadGateway, lost.StatusCode);
            await Send(true);
            await Send(true);
        }
        var (_, image) = await ImageRun("still");
        await PublishImage(image, reports);
        await Share("still", null, new Handler(_ => Task.FromResult(Answer(Still()))));
        foreach (string id in new[] { "new-run", "old-run" })
        {
            var recording = await VideoRun(id, id == "new-run", seconds: id == "new-run" ? 72 : 47);
            await box.PreparePlaytestSummaryAsync(recording.Summary, reports.RegistrationKey, "summary");
            await box.SendSummaryAsync(id, reports, PermitSummary);
            await box.PrepareReviewedPlaytestAsync(id, reports.RegistrationKey, "recording", recording.Approvals[..2]);
            await box.SendPlaytestEvidenceAsync(id, reports, (_, _) => Task.FromResult<IAsyncDisposable?>(new MemoryStream()));
        }
        await Share("new-run", "old-run", VideoProvider([]));
    }

    [Fact]
    public async Task AnalysisDeliveryNeedsBothFreshConsentAndSupportedReceiverAndRetriesOnlyTheResult()
    {
        var (settings, result, approval) = await ReviewedImage();
        var path = AnalysisJob.ResultPath(locks.FullName, result.AnalysisId);
        var bytes = File.ReadAllBytes(path);
        var verdict = Path.Combine(Runs, result.RunId, "transfer.json");
        var transfer = File.ReadAllBytes(verdict);
        var policy = File.ReadAllBytes(approval);
        int checks = 0;
        List<string> bodies = [];
        async Task<HttpResponseMessage> Send(HttpRequestMessage request)
        {
            if (request.RequestUri!.Segments.Last() == "token")
            {
                Assert.Equal("?scope=analyses:write", request.RequestUri.Query);
                return Grant("analyses:write");
            }
            if (request.Method == HttpMethod.Get)
            {
                Assert.Null(request.Content);
                Assert.EndsWith("/analysis-capabilities", request.RequestUri.AbsolutePath);
                if (++checks == 1) return new(HttpStatusCode.NotFound);
                if (checks == 2) File.Delete(approval);
                return Json(new { schemaVersion = 1, qaAnalysis = true, project = "project", runnerId = "runner" });
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.EndsWith($"/runs/{result.RunId}/analyses/{result.AnalysisId:D}", request.RequestUri.AbsolutePath);
            bodies.Add(await request.Content!.ReadAsStringAsync());
            if (bodies.Count == 1) throw new HttpRequestException("lost acknowledgement");
            return Json(new { analysisId = result.AnalysisId });
        }
        async Task Deliver(bool retry)
        {
            using var connection = Client(RunnerPermissions.SubmitAnalyses, Send);
            await AnalysisDelivery.DeliverAsync(settings, result.RunId, result.AnalysisId, connection, approval, retry, FakeByok, default);
        }
        await Assert.ThrowsAsync<HttpRequestException>(() => Deliver(false));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Deliver(true));
        Assert.Empty(bodies);
        File.WriteAllBytes(approval, policy);
        await Assert.ThrowsAsync<HttpRequestException>(() => Deliver(true));
        var entry = Path.Combine(locks.FullName, "analysis-outbox", result.AnalysisId + ".json");
        Assert.False(JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(entry)).GetProperty("Delivered").GetBoolean());
        File.AppendAllText(approval, " ");
        await Assert.ThrowsAsync<InvalidDataException>(() => Deliver(true));
        File.WriteAllBytes(approval, policy);
        File.AppendAllText(path, " ");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Deliver(true));
        File.WriteAllBytes(path, bytes);
        await Deliver(true);
        await Deliver(true);
        Assert.Equal(2, bodies.Count);
        Assert.Equal(bodies[0], bodies[1]);
        var body = JsonSerializer.Deserialize<JsonElement>(bodies[0]);
        Assert.Equal(Still().Observation, body.GetProperty("scenes")[0].GetProperty("observation").GetString());
        foreach (var secret in new[] { "references", "data:image", "private", FakeByok, "synthetic_registration",
            "Bearer", "apiKey", "estimated", "envelopeSha256" })
        {
            Assert.DoesNotContain(secret, bodies[0]);
            Assert.DoesNotContain(secret, File.ReadAllText(entry));
        }
        Assert.True(JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(entry)).GetProperty("Delivered").GetBoolean());
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(transfer, File.ReadAllBytes(verdict));
    }

    [Theory]
    [InlineData("ordinaryPermission")]
    [InlineData("withdrawn")]
    [InlineData("runOutput")]
    [InlineData("differentCloud")]
    [InlineData("imageChanged")]
    [InlineData("configurationChanged")]
    [InlineData("wrongRunner")]
    public async Task AnalysisDeliveryRejectsMissingOrChangedConsentBeforeSending(string mode)
    {
        var (settings, result, approval) = await ReviewedImage();
        int calls = 0;
        using var connection = Client(mode == "ordinaryPermission" ? RunnerPermissions.SubmitRuns : RunnerPermissions.SubmitAnalyses,
            _ => { calls++; return Task.FromResult(Grant("analyses:write")); });
        var original = JsonSerializer.Deserialize<AnalysisDelivery.Approval>(File.ReadAllBytes(approval), Settings.Json)!;
        if (mode == "runOutput") approval = Path.Combine(Runs, result.RunId, "approval.json");
        if (mode == "imageChanged") File.AppendAllText(Path.Combine(Runs, result.RunId, "private-file-0.png"), "tamper");
        if (mode == "configurationChanged") AnalysisSettings(settings.Cloud! with { Project = "elsewhere" });
        var change = mode switch
        {
            "withdrawn" => original with { ApprovedForSharing = false },
            "differentCloud" => original with { Cloud = original.Cloud with { Origin = "https://other.example" } },
            "wrongRunner" => original with { Cloud = original.Cloud with { RunnerId = "other" } },
            _ => original
        };
        File.WriteAllBytes(approval, JsonSerializer.SerializeToUtf8Bytes(change, Settings.Json));
        var error = await Record.ExceptionAsync(() => AnalysisDelivery.DeliverAsync(settings, result.RunId, result.AnalysisId,
            connection, approval, false, FakeByok, default));
        Assert.True(error is UnauthorizedAccessException or InvalidDataException, error?.ToString());
        Assert.Equal(0, calls);
    }
}
