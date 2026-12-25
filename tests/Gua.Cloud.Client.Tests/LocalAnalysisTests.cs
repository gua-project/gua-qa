using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Gua.QA.Cli;
using Gua.QA.Cli.Analysis;
using Gua.Reporting;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed partial class RunnerClientTests
{
    private const string FakeByok = "sk-local-not-a-real-api-key";
    private static readonly AnalysisOptions Full = new([], 5, 60, 1, false);
    private string Runs => Path.Combine(locks.FullName, "runs");
    private static byte[] TinyImage => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGMIAAAAUgBR9yHZtwAAAABJRU5ErkJggg==");

    private async Task<(LocalReport Report, ReportEnvelope Envelope)> ImageRun(string id = "ui-1",
        int count = 1, string type = "ui", byte[]? content = null)
    {
        var report = new LocalReport(Runs, id);
        var bytes = content ?? TinyImage;
        List<ArtifactReference> files = [];
        for (int i = 0; i < count; i++)
        {
            string name = $"private-file-{i}.png";
            File.WriteAllBytes(Path.Combine(report.DirectoryPath, name), bytes);
            files.Add(new(id, "image", name, bytes.Length, AnalysisJob.Digest(bytes)));
        }
        File.WriteAllText(Path.Combine(report.DirectoryPath, "result.json"), "private-verdict");
        File.WriteAllText(Path.Combine(report.DirectoryPath, "replay.json"), "private-replay");
        ReportEnvelope envelope = new(id, type, new("desktop", Guid.NewGuid(), "Windows", new string('a', 64)),
            new string('b', 40), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(2),
            "failed", 1, files);
        await report.SaveAsync(envelope);
        await report.SaveTransferAsync(TransferStatus.LocalOnly);
        return (report, envelope);
    }

    private static HttpResponseMessage Answer(params Description[] scenes) => Json(new
    {
        status = "completed",
        output = new object[] { new { type = "reasoning" }, new { type = "message", content = new[] {
            new { type = "output_text", text = JsonSerializer.Serialize(new { scenes }, Settings.Json) }
        } } }
    });

    private static Description Still(string observation = "メニューが表示されている") => new(0, 0, observation, "", "", "", "");
    private (AnalysisResult Result, string? Hash) ReadResult(AnalysisResult result)
    {
        var bytes = File.ReadAllBytes(AnalysisJob.ResultPath(locks.FullName, result.AnalysisId));
        var data = System.Text.Encoding.UTF8.GetString(bytes);
        foreach (string secret in new[] { FakeByok, "private-", "access_token", "unsafe-field", "data:image", "Bearer " })
            Assert.DoesNotContain(secret, data);
        return (JsonSerializer.Deserialize<AnalysisResult>(bytes, Settings.Json)!, AnalysisJob.Digest(bytes));
    }

    [Fact]
    public void AnalysisParserRequiresExplicitWindowsAndPaymentAndRejectsUnknownFlags()
    {
        var command = AnalyzeCommand.Parse(["--run", "ui"], false);
        Assert.False(command.Allow);
        Assert.Equal("full", command.Options.Mode);
        Assert.False(command.Options.Audio);
        var events = AnalyzeCommand.Parse(["--events", "input,checkpoint,state", "--audio", "--fps", "3",
            "--before-seconds", "0", "--after-seconds", "27", "--allow-external-ai"], true);
        Assert.Equal(0, events.Options.BeforeSeconds);
        Assert.Equal(27, events.Options.AfterSeconds);
        Assert.True(events.Allow);
        Assert.True(events.Options.Audio);
        foreach (string bad in new[] { "--run ../bad", "--run a --compare a", "--run a --run a", "--run a --fps 99",
            "--run a --events input,unknown", "--run a --before-seconds 2", "--run a --api-key private",
            "--run a --estimate --allow-external-ai", "--run a --allow-external-ai --allow-external-ai" })
            Assert.Throws<InvalidDataException>(() => AnalyzeCommand.Parse(bad.Split(' '), false));
        Assert.Throws<InvalidDataException>(() => AnalyzeCommand.Parse(["--run", "a"], true));
    }

    [Fact]
    public void AnalysisMergesWindowsClampsBothEndsAndDoesNotBridgeGaps()
    {
        var options = AnalyzeCommand.Parse(["--run", "test", "--events", "input,checkpoint"], false).Options;
        const long sec = 1_000_000;
        Observation[] events = [new("checkpoint", "c", 0, 58 * sec, 1), new("input", "a", 0, 2 * sec),
            new("state", "s", 0, 140 * sec), new("input", "b", 0, 216 * sec)];
        Assert.Equal(new Interval[] { new(0, 118 * sec), new(211 * sec, 220 * sec) },
            AnalysisSource.Select(options, 220 * sec, events, []));
        Assert.Equal(new Interval[] { new(0, 20 * sec), new(30 * sec, 43 * sec), new(50 * sec, 118 * sec),
            new(211 * sec, 220 * sec) }, AnalysisSource.Select(options, 220 * sec, events,
            [new(20 * sec, 30 * sec), new(43 * sec, 50 * sec)]));
        Assert.Equal(new Interval[] { new(0, 220 * sec) }, AnalysisSource.Select(Full, 220 * sec, [], []));
        Assert.Empty(AnalysisSource.Select(options, 220 * sec, [], []));
        Assert.Equal(new Interval(0, 2 * sec + 1), Assert.Single(AnalysisSource.Select(
            options with { AfterSeconds = 0 }, 220 * sec, [events[1]], [])));
    }

    [Fact]
    public async Task AnalysisEstimateIsOfflineAndMissingComparisonNeverBecomesPaidSingleRun()
    {
        await ImageRun();
        int calls = 0;
        var handler = new Handler(_ => { calls++; return Task.FromResult(Answer(Still())); });
        var (estimate, hash) = await AnalysisJob.RunAsync(locks.FullName, "ui-1", null, Full, false, FakeByok, default, handler);
        Assert.Equal("notAnalyzed", estimate.Status);
        Assert.Null(hash);
        Assert.Equal(1, estimate.Plan!.Estimate.Images);
        Assert.True(estimate.Plan.Estimate.ApproximateUsd > 0);
        Assert.False(Directory.Exists(Path.Combine(locks.FullName, "analysis")));
        var (failed, _) = await AnalysisJob.RunAsync(locks.FullName, "ui-1", "missing", Full, true, FakeByok, default, handler);
        Assert.Equal("failed", failed.Status);
        Assert.Equal("comparisonMissing", failed.Reason);
        Assert.Equal("missing", ReadResult(failed).Result.CompareRunId);
        Assert.False(Directory.Exists(Path.Combine(Runs, "missing")));
        var (missingKey, _) = await AnalysisJob.RunAsync(locks.FullName, "ui-1", null, Full, true, null, default, handler);
        Assert.Equal("missingOrInvalidKey", missingKey.Reason);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("ui", false)]
    [InlineData("visual", true)]
    public async Task AnalysisDescribesOnlyVerifiedImagesAndKeepsBothIdentities(string type, bool compare)
    {
        var (report, _) = await ImageRun(type: type);
        if (compare) await ImageRun("other", type: type);
        string? body = null;
        var before = Directory.GetFiles(report.DirectoryPath).ToDictionary(p => p, File.ReadAllBytes);
        var handler = new Handler(async request =>
        {
            Assert.Equal("https://api.openai.com/v1/responses", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer " + FakeByok, request.Headers.Authorization!.ToString());
            body = await request.Content!.ReadAsStringAsync();
            return Answer(Still() with { Difference = compare ? "同じ表示" : "" });
        });
        var (result, hash) = await AnalysisJob.RunAsync(locks.FullName, "ui-1", compare ? "other" : null,
            Full, true, FakeByok, default, handler);
        Assert.Equal("completed", result.Status);
        Assert.Equal(hash, ReadResult(result).Hash);
        Assert.Contains(Still().Observation, File.ReadAllText(AnalysisJob.ResultPath(locks.FullName, result.AnalysisId)));
        Assert.NotNull(body);
        foreach (var secret in new[] { "private", "ui-1", "other", FakeByok, "runId", "file_id", "commitSha" })
            Assert.DoesNotContain(secret, body);
        var json = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.False(json.GetProperty("store").GetBoolean());
        Assert.Equal(compare ? "gpt-6.3-astra" : "gpt-6.1-terra", json.GetProperty("model").GetString());
        Assert.Equal("low", json.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.True(json.GetProperty("text").GetProperty("format").GetProperty("strict").GetBoolean());
        Assert.Equal(compare ? 2 : 1, json.GetProperty("input")[0].GetProperty("content").EnumerateArray()
            .Count(p => p.GetProperty("type").GetString() == "input_image"));
        Assert.Equal(compare ? "other" : null, result.Plan!.Baseline?.RunId);
        Assert.Equal(compare, Assert.Single(result.Scenes).Baseline != null);
        Assert.Empty(result.Target!.UnanalyzedImages);
        Assert.Equal(before.Count, Directory.GetFiles(report.DirectoryPath).Length);
        foreach (var (file, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData("metadata")]
    [InlineData("replaced")]
    [InlineData("rawError")]
    [InlineData("redirect")]
    [InlineData("malformed")]
    [InlineData("keyEcho")]
    [InlineData("otherCredential")]
    [InlineData("runnerCredential")]
    [InlineData("hiddenDirection")]
    [InlineData("badCoverage")]
    [InlineData("hallucinatedSound")]
    public async Task AnalysisRejectsUnsafeInputsAndNeverPersistsErrors(string mode)
    {
        var bytes = TinyImage;
        if (mode == "metadata")
            bytes = [.. bytes[..^12], .. Convert.FromBase64String("AAAADXRFWHRvd25lcgBwcml2YXRl5aXH4A=="), .. bytes[^12..]];
        var (report, _) = await ImageRun(content: bytes);
        if (mode == "replaced") File.AppendAllText(Path.Combine(report.DirectoryPath, "private-file-0.png"), "tamper");
        int calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return Task.FromResult(mode switch
            {
                "redirect" => new HttpResponseMessage(HttpStatusCode.Redirect) { Content = new StringContent(FakeByok) },
                "malformed" => Json(new { unsafeField = FakeByok }),
                "keyEcho" => Answer(Still(FakeByok)),
                "otherCredential" => Answer(Still("画面にsk-other-not-real-keyと表示")),
                "runnerCredential" => Answer(Still("grc_test_registration")),
                "hiddenDirection" => Answer(Still("画面の\u202e表示")),
                "badCoverage" => Answer(Still() with { First = 1, Last = 1 }),
                "hallucinatedSound" => Answer(Still() with { Sound = "効果音" }),
                _ => throw new HttpRequestException("private-error " + FakeByok)
            });
        });
        var (result, hash) = await AnalysisJob.RunAsync(locks.FullName, "ui-1", null, Full, true, FakeByok, default, handler);
        Assert.Equal(mode is "metadata" or "replaced" ? 0 : 1, calls);
        Assert.Equal("failed", result.Status);
        Assert.Empty(result.Scenes);
        Assert.Equal(ReadResult(result).Hash, hash);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnalysisStopsOnCancelOrFailureWithoutRetryingOrLosingCompletedWork(bool cancel)
    {
        await ImageRun(count: 3);
        using var stop = new CancellationTokenSource();
        int calls = 0;
        var handler = new Handler(_ =>
        {
            if (++calls == 1) return Task.FromResult(Answer(Still()));
            if (cancel) stop.Cancel();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(FakeByok) });
        });
        var (result, _) = await AnalysisJob.RunAsync(locks.FullName, "ui-1", null, Full, true, FakeByok, stop.Token, handler);
        Assert.Equal(2, calls);
        Assert.Equal(cancel ? "cancelled" : "partial", result.Status);
        var saved = ReadResult(result).Result;
        Assert.Single(saved.Scenes);
        Assert.Equal(new[] { 1, 2 }, saved.Target!.UnanalyzedImages);
    }
}
