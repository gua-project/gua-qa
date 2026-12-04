using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Execution;
using Gua.Execution.Cloud;
using Gua.QA.Cli;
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
            Assert.Equal("ui", payload.GetProperty("testType").GetString());
            Assert.False(payload.TryGetProperty("entryPoint", out _));
            return new(HttpStatusCode.Created) { Content = JsonContent.Create(new { runId }) };
        }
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
                new(new("job", "attempt", "profile"), id), new VerifiedProduct("game", "game", sha, null), 0, default, "ui");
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
