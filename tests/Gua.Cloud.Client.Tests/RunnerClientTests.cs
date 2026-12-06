using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed partial class RunnerClientTests : IDisposable
{
    private readonly DirectoryInfo locks = Directory.CreateTempSubdirectory();
    private readonly RunnerEndpoint endpoint = new("https://cloud.example", "project");
    private static readonly JsonElement Run = JsonSerializer.SerializeToElement(new { runId = "abc" });
    private sealed class Source : IRunnerCredentialSource
    {
        public byte[] Read(RunnerEndpoint endpoint) => "synthetic_registration"u8.ToArray();
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    private RunnerCloudClient Client(RunnerPermissions permissions, Func<HttpRequestMessage, Task<HttpResponseMessage>> send) =>
        new(endpoint, "runner", permissions, new Source(), new Handler(send), locks.FullName);

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(value) };

    private static HttpResponseMessage Grant(string scope, string id = "runner") =>
        Json(new { id, scope, expiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(), accessToken = "access" });

    [Fact]
    public void EndpointMatchesPlaytestAndSeparatesProjectsAndOrigins()
    {
        var digest = Convert.ToHexString(SHA256.HashData("https://cloud.example/project"u8));
        Assert.Equal("Gua.Playtest/CloudRunner/" + digest, endpoint.CredentialTarget);
        Assert.Equal(endpoint.CredentialTarget, new RunnerEndpoint("https://CLOUD.example:443/", "project").CredentialTarget);
        Assert.NotEqual(endpoint.CredentialTarget, new RunnerEndpoint("https://cloud.example", "Project").CredentialTarget);
        Assert.NotEqual(endpoint.CredentialTarget, new RunnerEndpoint("https://other.example", "project").CredentialTarget);
        Assert.Throws<ArgumentException>(() => new RunnerEndpoint("http://cloud.example", "project"));
        Assert.Throws<ArgumentException>(() => new RunnerEndpoint("https://a@cloud.example", "project"));
        Assert.Throws<ArgumentException>(() => new RunnerEndpoint("https://cloud.example", "../project"));
    }

    [Fact]
    public void PlatformVaultRotatesAndForgetsOnlySelectedProject()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return;
        string testProject = Guid.NewGuid().ToString("N");
        var first = new RunnerEndpoint("https://vault-test.invalid", testProject);
        var other = new RunnerEndpoint("https://vault-test.invalid", testProject + "b");
        var vault = RunnerCredentialStore.ForCurrentUser();
        try
        {
            vault.Store(first, "old"u8);
            vault.Store(other, "other"u8);
            vault.Store(first, "rotated"u8);
            Assert.Equal("rotated"u8.ToArray(), vault.Read(first));
            vault.Forget(first);
            Assert.Throws<IOException>(() => vault.Read(first));
            Assert.Equal("other"u8.ToArray(), vault.Read(other));
        }
        finally
        {
            vault.Forget(first);
            vault.Forget(other);
        }
    }

    [Fact]
    public async Task WorkerClaimsWithStoredPlatformCredential()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return;
        var registration = new RunnerEndpoint("https://vault-test.invalid", Guid.NewGuid().ToString("N"));
        var vault = RunnerCredentialStore.ForCurrentUser();
        try
        {
            vault.Store(registration, "fixture-registration"u8);
            var requests = new List<string>();
            using var client = new RunnerCloudClient(registration, "runner", RunnerPermissions.WorkJobs, vault,
                new Handler(request =>
                {
                    string operation = request.RequestUri!.Segments.Last() + request.RequestUri.Query;
                    requests.Add(operation);
                    if (operation == "token?scope=jobs:work")
                    {
                        Assert.Equal("Bearer fixture-registration", request.Headers.Authorization!.ToString());
                        return Task.FromResult(Grant("jobs:work"));
                    }
                    Assert.Equal("Bearer access", request.Headers.Authorization!.ToString());
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
                }), locks.FullName);
            Assert.Null(await client.ClaimAsync(JsonSerializer.SerializeToElement(new { profileIds = new[] { "desktop" } })));
            Assert.Equal(new[] { "token?scope=jobs:work", "claim" }, requests);
        }
        finally { vault.Forget(registration); }
    }

    [Fact]
    public async Task SeparatePermissionsAndWireContracts()
    {
        var calls = new List<string>();
        async Task<HttpResponseMessage> Send(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            Assert.Equal("https://cloud.example", uri.GetLeftPart(UriPartial.Authority));
            const string root = "/api/v1/projects/project/runner/";
            Assert.StartsWith(root, uri.AbsolutePath);
            string path = uri.PathAndQuery[root.Length..];
            calls.Add(path);
            if (path.StartsWith("token?scope="))
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("Bearer synthetic_registration", request.Headers.Authorization!.ToString());
                return Grant(path["token?scope=".Length..]);
            }
            Assert.Equal("Bearer access", request.Headers.Authorization!.ToString());
            Assert.Equal(path == "self" ? HttpMethod.Get : HttpMethod.Post, request.Method);
            if (path == "self") return Json(new { id = "runner", project = "project", name = "Test" });
            var json = await request.Content!.ReadFromJsonAsync<JsonElement>();
            if (path == "runs") { Assert.Equal("abc", json.GetProperty("runId").GetString()); return Json(Run, HttpStatusCode.Created); }
            return new(HttpStatusCode.NoContent);
        }

        using var reporter = Client(RunnerPermissions.SubmitRuns, Send);
        using var worker = Client(RunnerPermissions.WorkJobs, Send);
        Assert.Equal("Test", (await reporter.GetSelfAsync()).Name);
        await reporter.SubmitRunAsync(Run);
        Assert.Null(await worker.ClaimAsync(JsonSerializer.SerializeToElement(new { profileIds = new[] { "local" } })));
        await worker.HeartbeatAsync("job", "attempt");
        await worker.CompleteAsync("job", "attempt", JsonSerializer.SerializeToElement(new { outcome = "CliExit0" }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reporter.HeartbeatAsync("job", "attempt"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => worker.SubmitRunAsync(Run));
        await Assert.ThrowsAsync<ArgumentException>(() => worker.HeartbeatAsync("..", "attempt"));
        Assert.Equal(new[] { "token?scope=runner:self", "self", "token?scope=runs:write", "runs",
            "token?scope=jobs:work", "claim", "token?scope=jobs:work", "jobs/job/attempts/attempt/heartbeat",
            "token?scope=jobs:work", "jobs/job/attempts/attempt/complete" }, calls);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("runner")]
    [InlineData("scope")]
    [InlineData("malformed")]
    [InlineData("redirect")]
    public async Task BadGrantStopsBeforeOperationAndOmitsResponseSecrets(string mode)
    {
        int count = 0;
        using var client = Client(RunnerPermissions.WorkJobs, _ =>
        {
            count++;
            return Task.FromResult(mode switch
            {
                "runner" => Grant("jobs:work", "wrong"),
                "scope" => Grant("runs:write"),
                "malformed" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("synthetic_registration") },
                _ => Json(new { error = "synthetic_registration" },
                    mode == "redirect" ? HttpStatusCode.Redirect : HttpStatusCode.Unauthorized)
            });
        });
        var error = await Record.ExceptionAsync(() => client.HeartbeatAsync("job", "attempt"));
        Assert.NotNull(error);
        Assert.DoesNotContain("synthetic_registration", error.ToString());
        Assert.Equal(1, count);
        if (mode == "revoked") Assert.Equal(HttpStatusCode.Unauthorized, Assert.IsType<HttpRequestException>(error).StatusCode);
    }

    [Fact]
    public async Task MismatchedReceiptCannotConfirmRun()
    {
        using var client = Client(RunnerPermissions.SubmitRuns, request => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/token") ? Grant("runs:write") : Json(new { runId = "other" })));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SubmitRunAsync(Run));
    }

    [Fact]
    public async Task LockCoversAuthorizedResponseAcrossClients()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var first = Client(RunnerPermissions.SubmitRuns, async r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/token")) return Grant("runs:write");
            entered.SetResult();
            await finish.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return Json(Run);
        });
        using var second = Client(RunnerPermissions.WorkJobs, _ => throw new InvalidOperationException("Unexpected exchange"));
        var sending = first.SubmitRunAsync(Run);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.HeartbeatAsync("job", "attempt", timeout.Token));
        }
        finally { finish.SetResult(); }
        await sending;
    }

    public void Dispose() => locks.Delete(true);
}
