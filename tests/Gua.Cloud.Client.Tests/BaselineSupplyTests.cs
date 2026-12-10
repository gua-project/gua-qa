using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Execution.Cloud;
using Gua.QA.Cli;
using Gua.Reporting;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed class BaselineSupplyTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGPgAgAADAALZzornAAAAABJRU5ErkJggg==");
    private static readonly ResolvedBaseline Pin = new("menu", "pc", 1, 1, Guid.NewGuid().ToString("D"),
        Convert.ToHexStringLower(SHA256.HashData(Png)), new string('b', 40));

    private sealed class Credentials : IRunnerCredentialSource
    {
        public byte[] Read(RunnerEndpoint endpoint) => "fixture_registration"u8.ToArray();
    }

    private sealed class Server(string mode) : HttpMessageHandler
    {
        public int Reads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            HttpResponseMessage Reply(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("?scope=baselines:read", request.RequestUri!.Query);
                return Task.FromResult(Reply(new { id = "runner", scope = "baselines:read", accessToken = "test",
                    expiresAt = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds() }));
            }
            Reads++;
            var uri = request.RequestUri!;
            Assert.Equal("Bearer test", request.Headers.Authorization!.ToString());
            Assert.Equal("/api/v1/projects/game/runner/baselines/menu/pc/1/1", uri.AbsolutePath);
            Assert.Contains("baselineBranch=release%2F1.x", uri.Query);
            Assert.Contains("artifact=" + Pin.Artifact, uri.Query);
            Assert.Contains("sha256=" + Pin.Sha256, uri.Query);
            if (mode == "unavailable") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (uri.Query.Contains("format=png"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new ByteArrayContent(mode == "invalid PNG" ? new byte[100] : Png) });
            return Task.FromResult(Reply(new { project = "game", Pin.Name, Pin.Environment, Pin.Width, Pin.Height,
                Pin.Artifact, approvedBy = "reviewer", approvedAt = 1, Pin.Sha256, runId = "original", Pin.SourceCommitSha,
                baselineBranch = mode == "other branch" ? "main" : "release/1.x" }));
        }
    }

    [Theory]
    [InlineData("valid", null)]
    [InlineData("other branch", "verification_failed")]
    [InlineData("invalid PNG", "verification_failed")]
    [InlineData("unavailable", "fetch_failed")]
    public async Task OnlyVerifiedFixedApprovalIsAvailableOffline(string mode, string? failure)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new Settings(1, root.FullName, root.FullName, new(), new("game", "runner", "https://cloud.example"));
            var spec = new VisualBaseline("menu", "pc", 1, 1, BaselineBranch: "main");
            var server = new Server(mode);
            using var client = new RunnerCloudClient(new("https://cloud.example", "game"), "runner",
                RunnerPermissions.ReadBaselines, new Credentials(), server, root.FullName);
            var assignment = new JobAssignment("job", "attempt", "desktop", BaselineBranch: "release/1.x", Baselines: [Pin]);
            Task<BaselineSupply> Run(Settings config, JobAssignment job, RunnerCloudClient? reader) =>
                BaselineSupply.ResolveAsync(config, spec, new(job, "run"), reader, new ProcessStartInfo(),
                    Path.Combine(root.FullName, Guid.NewGuid().ToString("N")), default);
            var supply = await Run(settings, assignment, client);
            Assert.Equal(failure, supply.Failure);
            Assert.Equal("release/1.x", supply.Branch);
            if (failure != null) { Assert.Null(supply.Image); return; }
            Assert.Equal(2, server.Reads);
            Assert.Equal(Pin.SourceCommitSha, supply.SourceCommitSha);
            Assert.Equal(Pin.Sha256, supply.Image!.Sha256);
            // A new local approval may move the pointer without changing the version fixed by the job.
            var other = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGOIAgAAXABb2LRWWgAAAABJRU5ErkJggg==");
            new LocalBaselines(root.FullName, spec with { BaselineBranch = "release/1.x" }, settings.Cloud)
                .Approve(new MemoryStream(other), Convert.ToHexStringLower(SHA256.HashData(other)));
            Assert.Equal(supply.Image.Sha256, (await Run(settings, assignment, null)).Image!.Sha256);
            Assert.Equal("unapproved", (await Run(settings, assignment with { Baselines = [] }, null)).Failure);
            Assert.Equal("fetch_failed", (await Run(settings, assignment with { BaselineBranch = "main" }, null)).Failure);
            foreach (var cloud in new[] { settings.Cloud! with { Project = "other" }, settings.Cloud! with { Origin = "https://other.example" } })
                Assert.Equal("fetch_failed", (await Run(settings with { Cloud = cloud }, assignment, null)).Failure);
            var png = Directory.GetFiles(Path.Combine(root.FullName, "baselines"), Pin.Sha256 + ".png", SearchOption.AllDirectories).Single();
            File.WriteAllBytes(png, other);
            Assert.Equal("verification_failed", (await Run(settings, assignment, null)).Failure);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void CloudProjectionKeepsBaselineAndTestedCommitsSeparate()
    {
        var point = new VisualCheckpoint("menu", "pc", 1, 1, "passed", "matched", 0, Pin.Sha256, [],
            "release/1.x", Pin.SourceCommitSha);
        var run = new ReportEnvelope("run", "visual", new("desktop", Guid.NewGuid(), "Windows", Pin.Sha256),
            new string('a', 40), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "passed", 0, [], VisualCheckpoints: [point]);
        var payload = ProfileTest.VisualRun(run);
        var result = payload.GetProperty("visualCheckpoints")[0];
        Assert.Equal(Pin.SourceCommitSha, result.GetProperty("baselineSourceCommitSha").GetString());
        Assert.Equal(Pin.Sha256, result.GetProperty("baselineSha256").GetString());
        Assert.Equal(point.BaselineBranch, result.GetProperty("baselineBranch").GetString());
        Assert.Equal(run.CommitSha, payload.GetProperty("commitSha").GetString());
        Assert.False(result.TryGetProperty("artifacts", out _));
        Assert.False(payload.TryGetProperty("assignment", out _));
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("postProcessingComplete").ValueKind);
    }
}
