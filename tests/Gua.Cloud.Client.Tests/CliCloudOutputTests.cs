using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Execution;
using Gua.Execution.Cloud;
using Gua.QA.Cli;
using Gua.Reporting;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed class CliCloudOutputTests
{
    private sealed class Credentials : IRunnerCredentialSource
    {
        public byte[] Read(RunnerEndpoint endpoint) => "fixture_registration"u8.ToArray();
    }

    private sealed class Server(string runId) : HttpMessageHandler
    {
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            if (request.RequestUri!.Query == "?scope=runs:write")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "runner", scope = "runs:write",
                    accessToken = "test_access", expiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() }) };
            Assert.EndsWith("/runs", request.RequestUri.AbsolutePath);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(runId, payload.GetProperty("runId").GetString());
            Assert.False(payload.TryGetProperty("testType", out _));
            Assert.False(payload.TryGetProperty("entryPoint", out _));
            return new(HttpStatusCode.Created) { Content = JsonContent.Create(new { runId }) };
        }
    }

    [Theory]
    [InlineData("ui", true)]
    [InlineData("visual", false)]
    public void QaProjectionIncludesOnlyPublicResults(string kind, bool assigned)
    {
        var start = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.FromHours(9));
        var job = assigned ? Guid.NewGuid().ToString() : null;
        var attempt = assigned ? Guid.NewGuid().ToString() : null;
        var device = Guid.NewGuid();
        UiCaseSummary? cases = kind == "ui" ? new(2, 1, 1, [new("Test.Menu", new("Menu.cs", 42))],
            [new("Test.Menu", 0, 1, 0)]) : null;
        var run = new ReportEnvelope("run", kind, new("desktop", device, "iOS", new string('A', 64)),
            null, start, start.AddSeconds(1), "failed", 42, [new("run", "report", "private.trx", 1, new string('b', 64))],
            job, attempt, cases);
        var body = ProfileTest.QaRunV2(run);
        Assert.Equal(2, body.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(kind, body.GetProperty("testType").GetString());
        Assert.Equal(42, body.GetProperty("exitCode").GetInt32());
        Assert.Equal("2026-12-10T03:00:00.000Z", body.GetProperty("startedAt").GetString());
        Assert.Equal("2026-12-10T03:00:01.000Z", body.GetProperty("finishedAt").GetString());
        var environment = body.GetProperty("environment");
        Assert.Equal(device, environment.GetProperty("deviceId").GetGuid());
        Assert.Equal("iOS", environment.GetProperty("platform").GetString());
        Assert.Equal(new string('a', 64), environment.GetProperty("buildSha256").GetString());
        Assert.Empty(body.GetProperty("artifacts").EnumerateArray());
        Assert.DoesNotContain("private.trx", body.GetRawText());
        Assert.False(body.TryGetProperty("visualCheckpoints", out _));
        Assert.Equal(assigned, body.TryGetProperty("assignment", out var lease));
        if (assigned)
        {
            Assert.Equal(job, lease.GetProperty("jobId").GetString());
            Assert.Equal(attempt, lease.GetProperty("attemptId").GetString());
        }
        Assert.Equal(cases != null, body.TryGetProperty("uiCases", out var ui));
        if (cases != null)
            Assert.Equal(JsonSerializer.Serialize(cases, Settings.Json), ui.GetRawText());
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("other run")]
    [InlineData("extra field")]
    public async Task OnlyMatchingMetadataCanBeRegistered(string variant)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string id = Guid.NewGuid().ToString("N");
            string sha = new('a', 64);
            var run = JsonSerializer.SerializeToNode(new { schemaVersion = 1, runId = id, trigger = "manual",
                buildId = "fixture", commitSha = (string?)null, scenarioId = "scene", definitionVersion = "1",
                scenarioSha256 = sha, environmentSha256 = sha, device = new { id = "desktop", os = "Windows" },
                result = new { runId = id, status = "Passed", reason = "GoalSatisfied", origin = "Condition", postProcessingComplete = true },
                cli = new { runId = id, status = "Passed", reason = "GoalSatisfied", exitCode = 0, postProcessingComplete = true },
                connection = "ready", report = (object?)null })!;
            if (variant == "other run") run["runId"] = "other";
            if (variant == "extra field") run["game"] = "private game bytes";
            File.WriteAllText(Path.Combine(root.FullName, "cloud-run.json"), run.ToJsonString());
            var server = new Server(id);
            using var client = new RunnerCloudClient(new("https://cloud.example", "game"), "runner",
                RunnerPermissions.SubmitRuns, new Credentials(), server, root.FullName);
            Task<JobResult> Submit() => ProfileTest.SubmitCloudRunAsync(client, root.FullName,
                new(new("job", "attempt", "profile"), id), new VerifiedProduct("game", "game", sha, null), 0, default);
            if (variant == "valid")
            {
                Assert.Equal(id, (await Submit()).RegisteredRunId);
                Assert.Equal(2, server.Requests);
            }
            else
            {
                if (variant == "other run") await Assert.ThrowsAsync<InvalidDataException>(Submit);
                else await Assert.ThrowsAsync<JsonException>(Submit);
                Assert.Equal(0, server.Requests);
            }
        }
        finally { root.Delete(true); }
    }
}
