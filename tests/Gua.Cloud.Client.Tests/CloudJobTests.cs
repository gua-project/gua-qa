using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Execution;
using Gua.Execution.Cloud;
using Gua.QA.Cli;
using Gua.Reporting;
using Gua.QA.Runner;
using Xunit;

namespace Gua.Cloud.Client.Tests;

// The offline Git fixture redirects its synthetic GitHub URL only inside this test process.
[CollectionDefinition("Runner Git configuration", DisableParallelization = true)]
public sealed class RunnerGitCollection;

[Collection("Runner Git configuration")]
public sealed class CloudJobTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private readonly RunnerEndpoint endpoint = new("https://cloud.example", "game");
    private readonly Server server = new();
    private static readonly JobAssignment Manual = new("job", "first", "desktop");
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value, options: Wire) };
    private sealed class Credentials : IRunnerCredentialSource
    {
        public byte[] Read(RunnerEndpoint endpoint) => "test_registration"u8.ToArray();
    }

    private sealed class Server : HttpMessageHandler
    {
        internal object? Assignment = Manual;
        internal Func<int, HttpStatusCode> Heartbeat = _ => HttpStatusCode.NoContent;
        internal Func<int, HttpStatusCode> Complete = _ => HttpStatusCode.NoContent;
        internal readonly List<JsonElement> Completions = [];
        internal JsonElement Advertisement;
        internal JsonElement Submitted;
        internal int Beats;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal(HttpMethod.Post, request.Method);
            if (uri.AbsolutePath.EndsWith("/token"))
                return Json(new { id = "runner", scope = uri.Query["?scope=".Length..], accessToken = "temporary", expiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() });
            Assert.Equal("Bearer temporary", request.Headers.Authorization!.ToString());
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (uri.AbsolutePath.EndsWith("/runs"))
            {
                Submitted = body;
                return Json(new { runId = body.GetProperty("runId").GetString() });
            }
            if (uri.AbsolutePath.EndsWith("/claim"))
            {
                Advertisement = body;
                return Assignment == null ? new(HttpStatusCode.NoContent) : Json(Assignment);
            }
            if (uri.AbsolutePath.EndsWith("/heartbeat"))
            {
                Assert.Empty(body.EnumerateObject());
                return new(Heartbeat(Interlocked.Increment(ref Beats)));
            }
            Assert.EndsWith("/complete", uri.AbsolutePath);
            Assert.All(body.EnumerateObject(), p => Assert.Contains(p.Name, new[] { "outcome", "runId" }));
            Completions.Add(body);
            return new(Complete(Completions.Count));
        }
    }

    private RunnerCloudClient Client() => new(endpoint, "runner", RunnerPermissions.WorkJobs, new Credentials(), server, root.FullName);

    private sealed class Device : IDeviceProvider
    {
        public Guid DeviceId { get; } = Guid.NewGuid();
        public int Starts, Disposals;
        public IDeviceSession Open() => new Session(this);
        private sealed class Session(Device device) : IDeviceSession
        {
            public Task DeployAsync(VerifiedProduct product, CancellationToken token) => Task.CompletedTask;
            public Task StartAsync(StartMode mode, VerifiedProduct product, CancellationToken token)
            {
                device.Starts++;
                return Task.CompletedTask;
            }
            public ValueTask DisposeAsync() { device.Disposals++; return ValueTask.CompletedTask; }
        }
    }

    private LocalJobProfile Profile(Device device, Func<JobAttempt, CancellationToken, Task<JobResult>> run)
    {
        File.WriteAllText(Path.Combine(root.FullName, "game"), "game contents");
        var source = new ExistingProduct(new("game", "game", Convert.ToHexString(SHA256.HashData("game contents"u8))));
        return new("game", "desktop", new(Path.Combine(root.FullName, "devices"), root.FullName), source, device,
            new StartMode.Launch(), TimeSpan.FromSeconds(10), (attempt, _, ct) => run(attempt, ct));
    }

    private CloudJobWorker Worker(RunnerCloudClient client, LocalJobProfile profile, int budget = 3000) =>
        new(client, root.FullName, [profile], TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(budget));

    [Fact]
    public async Task RestartResendsSameCompletionAndRejectsOtherAttempts()
    {
        var device = new Device();
        var profile = Profile(device, (attempt, _) => Task.FromResult(new JobResult(0, attempt.RunId)));
        using var client = Client();
        server.Complete = n => n == 1 ? throw new HttpRequestException("disconnected") : HttpStatusCode.NoContent;
        await Assert.ThrowsAsync<HttpRequestException>(() => Worker(client, profile).PollAsync(default));
        await Worker(client, profile).PollAsync(default);
        Assert.Equal(server.Completions[0].GetRawText(), server.Completions[1].GetRawText());
        Assert.True(Guid.TryParseExact(server.Completions[1].GetProperty("runId").GetString(), "N", out _));
        Assert.False(server.Advertisement.TryGetProperty("supportsGitHubSource", out _));
        server.Assignment = Manual with { ProfileId = "other" };
        await Worker(client, profile).PollAsync(default);
        Assert.Equal("ProfileRejected", Result());
        server.Assignment = Manual with { AttemptId = "next" };
        await Worker(client, profile).PollAsync(default);
        Assert.Equal("AlreadyClaimed", Result());
        Assert.False(server.Completions[^1].TryGetProperty("runId", out _));
        Assert.Equal(1, device.Starts);
        Assert.Equal(1, device.Disposals);
    }

    [Fact]
    public async Task VisualRetryRequiresOriginalPinsAndRunsOncePerAttempt()
    {
        using var client = Client();
        var device = new Device();
        var pin = new ResolvedBaseline("menu", "pc", 1, 1, Guid.NewGuid().ToString(), new string('a', 64), new string('b', 40));
        var job = Manual with { BaselineBranch = "main", Baselines = [pin] };
        var profile = Profile(device, (attempt, _) => Task.FromResult(new JobResult(1, attempt.RunId)));
        server.Assignment = job;
        await Worker(client, profile).PollAsync(default);
        server.Assignment = job with { AttemptId = "retry", Baselines = [pin with { Sha256 = new string('c', 64) }] };
        await Worker(client, profile).PollAsync(default);
        Assert.Equal("AlreadyClaimed", Result());
        server.Assignment = job with { AttemptId = "retry" };
        await Worker(client, profile).PollAsync(default);
        await Worker(client, profile).PollAsync(default);
        Assert.Equal("CliExit1", Result());
        Assert.Equal(server.Completions[^2].GetRawText(), server.Completions[^1].GetRawText());
        Assert.Equal(2, device.Starts);
    }

    private string? Result() => server.Completions[^1].GetProperty("outcome").GetString();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevocationOrLeaseExpiryStopsExecution(bool disconnected)
    {
        using var client = Client();
        var device = new Device();
        var profile = Profile(device, async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new(0); });
        server.Heartbeat = n => n == 1 ? HttpStatusCode.NoContent :
            disconnected ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Conflict;
        await Worker(client, profile, 350).PollAsync(default).WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(1, device.Disposals);
        Assert.Empty(server.Completions);
        server.Heartbeat = _ => HttpStatusCode.NoContent;
        await Worker(client, profile).PollAsync(default);
        Assert.Equal("AlreadyClaimed", Result());
        Assert.Equal(1, device.Starts);
    }

    [Fact]
    public async Task ShortDisconnectRenewsAndCompletesOnce()
    {
        using var client = Client();
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Heartbeat = n =>
        {
            if (n >= 3) recovered.TrySetResult();
            return n == 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NoContent;
        };
        var profile = Profile(new(), async (_, ct) => { await recovered.Task.WaitAsync(ct); return new(0); });
        await Worker(client, profile).PollAsync(default);
        Assert.Single(server.Completions);
        Assert.Equal("CliExit0", Result());
    }

    [Fact]
    public async Task UnconfirmedCorrelationCannotBecomeSuccess()
    {
        using var client = Client();
        server.Complete = n => n == 1 ? HttpStatusCode.Conflict : HttpStatusCode.NoContent;
        var device = new Device();
        var profile = Profile(device, (a, _) => Task.FromResult(new JobResult(0, a.RunId)));
        await Worker(client, profile).PollAsync(default);
        Assert.Equal("CliExit12", Result());
        Assert.False(server.Completions[^1].TryGetProperty("runId", out _));
        await Worker(client, profile).PollAsync(default);
        Assert.Equal("CliExit12", Result());
        Assert.Equal(1, device.Starts);
    }

    [Fact]
    public async Task OnlyRegisteredProjectProfileAndExecutionSettingsAreUsed()
    {
        using var client = Client();
        var device = new Device();
        var profile = Profile(device, (_, _) => Task.FromResult(new JobResult(0)));
        Assert.Throws<ArgumentException>(() => Worker(client, profile with { Project = "different" }));
        var worker = Worker(client, profile);
        server.Assignment = null;
        await worker.PollAsync(default);
        Assert.Empty(server.Completions);
        Assert.Equal(new[] { "desktop" }, server.Advertisement.GetProperty("profileIds").Deserialize<string[]>());
        server.Assignment = new { jobId = "job", attemptId = "attempt", profileId = "desktop", command = "other", device = "other" };
        await worker.PollAsync(default);
        Assert.Equal("ProfileRejected", Result());
        server.Assignment = Manual with { ProfileId = "other" };
        await worker.PollAsync(default);
        Assert.Equal("ProfileRejected", Result());
        Assert.Equal(0, device.Starts);
    }

    [Fact]
    public async Task AutomaticCommitAppliesOnlyToMatchingRegisteredGitProfile()
    {
        var build = new GitBuild("https://github.com/example/game.git", "refs/heads/main", new string('1', 40), root.FullName, null!);
        var profile = Profile(new(), (_, _) => Task.FromResult(new JobResult(0))) with { Product = build, AllowGitHubSource = true };
        using var client = Client();
        server.Assignment = null;
        await Worker(client, profile).PollAsync(default);
        Assert.True(server.Advertisement.GetProperty("supportsGitHubSource").GetBoolean());
        foreach (char c in "ab")
        {
            var source = new AssignedSource("example/game", build.TrustedRef, new string(c, 40));
            var automatic = Manual with { Trigger = "automatic", Source = source };
            Assert.NotNull(profile.Prepare(automatic));
            Assert.Null((profile with { AllowGitHubSource = false }).Prepare(automatic));
            Assert.Null(profile.Prepare(automatic with { Source = source with { Repository = "example/other" } }));
            Assert.Null(profile.Prepare(automatic with { Source = source with { Ref = "refs/heads/other" } }));
            Assert.Null(profile.Prepare(automatic with { Source = source with { CommitSha = "HEAD" } }));
            Assert.Null(profile.Prepare(automatic with { Trigger = null }));
        }
        Assert.NotNull(profile.Prepare(Manual));
    }

    [Fact]
    public async Task ConcurrentPollAndCallerCancellationDoNotRelaunchTheJob()
    {
        using var client = Client();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new Device();
        var profile = Profile(device, async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new(0);
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = Worker(client, profile).PollAsync(stop.Token);
        await started.Task.WaitAsync(stop.Token);
        await Assert.ThrowsAsync<IOException>(() => Worker(client, profile).PollAsync(stop.Token));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(1, device.Disposals);
        Assert.Empty(server.Completions);
        await Worker(client, profile).PollAsync(default);
        Assert.Equal("AlreadyClaimed", Result());
        Assert.Equal(1, device.Starts);
    }

    private sealed class FixtureBuild(string products) : IBuildProvider
    {
        internal string Checkout { get; private set; } = "";
        public async Task<Product> BuildAsync(string sourceDirectory, string commitSha, CancellationToken token)
        {
            Checkout = sourceDirectory;
            string file = Path.Combine(products, Guid.NewGuid().ToString("N"));
            byte[] bytes = await File.ReadAllBytesAsync(Path.Combine(sourceDirectory, "game"), token);
            await File.WriteAllBytesAsync(file, bytes, token);
            return new(Path.GetFileName(file), Path.GetFileName(file), Convert.ToHexString(SHA256.HashData(bytes)), commitSha);
        }
    }

    private async Task WithRepository(Func<string, List<string>, Task> run)
    {
        string repo = root.CreateSubdirectory("upstream").FullName;
        async Task<string> Git(params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            var output = await child.StandardOutput.ReadToEndAsync();
            await child.WaitForExitAsync();
            Assert.Equal(0, child.ExitCode);
            return output.Trim();
        }
        string? original = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
        try
        {
            const string repository = "https://github.com/example/offline-fixture";
            var config = Path.Combine(root.FullName, "gitconfig");
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", config);
            await Git("config", "--file", config, "url." + new Uri(repo).AbsoluteUri + ".insteadOf", repository);
            await Git("init", "-b", "main");
            var commits = new List<string>();
            foreach (var content in new[] { "first", "second" })
            {
                File.WriteAllText(Path.Combine(repo, "game"), content);
                if (content == "second")
                    foreach (var folder in new[] { "tests/UI", "tests/Integration" })
                    {
                        var directory = Directory.CreateDirectory(Path.Combine(repo, folder));
                        File.WriteAllText(Path.Combine(directory.FullName, "MenuTests.cs"), new string('\n', 41) + "// " + folder);
                    }
                await Git("add", ".");
                await Git("-c", "user.name=fixture", "-c", "user.email=fixture@localhost", "commit", "-m", content);
                commits.Add(await Git("rev-parse", "HEAD"));
            }
            await run(repository, commits);
        }
        finally { Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", original); }
    }

    [Fact]
    public Task TwoAutomaticCommitsAndManualPinRunThroughTheSameProfile() =>
        WithRepository(async (repository, commits) =>
        {
            var device = new Device();
            var runs = new List<(string Job, string? Sha, string Bytes, string Run)>();
            var profile = Profile(device, (_, _) => throw new InvalidOperationException()) with
            {
                AllowGitHubSource = true,
                Product = new GitBuild(repository, "refs/heads/main", commits[0], root.CreateSubdirectory("scratch").FullName,
                    new FixtureBuild(root.FullName)),
                Adapter = async (attempt, context, ct) =>
                {
                    runs.Add((attempt.Assignment.JobId, context.Product.CommitSha,
                        await File.ReadAllTextAsync(context.Product.EntryPoint, ct), attempt.RunId));
                    return new(0);
                }
            };
            using var client = Client();
            var worker = Worker(client, profile);
            foreach (var sha in commits)
            {
                server.Assignment = Manual with { JobId = "auto-" + sha, Trigger = "automatic",
                    Source = new("example/offline-fixture", "refs/heads/main", sha) };
                await worker.PollAsync(default);
            }
            server.Assignment = Manual;
            await worker.PollAsync(default);
            Assert.Equal(new[] { "auto-" + commits[0], "auto-" + commits[1], Manual.JobId }, runs.Select(r => r.Job));
            Assert.Equal(new[] { commits[0], commits[1], commits[0] }, runs.Select(r => r.Sha));
            Assert.Equal(new[] { "first", "second", "first" }, runs.Select(r => r.Bytes));
            Assert.Equal(3, runs.Select(r => r.Run).Distinct().Count());
            Assert.Equal(3, device.Disposals);
            Assert.All(server.Completions, c => Assert.Equal("CliExit0", c.GetProperty("outcome").GetString()));
        });

    [Theory]
    [InlineData(null, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public Task AutomaticUiFailureReachesRunEndpoint(bool? configured, bool enabled) =>
        WithRepository(async (repository, commits) =>
        {
            var device = new Device();
            var builder = new FixtureBuild(root.FullName);
            using var jobs = Client();
            using var reporter = new RunnerCloudClient(endpoint, "runner", RunnerPermissions.SubmitRuns,
                new Credentials(), server, root.FullName);
            var json = JsonSerializer.SerializeToNode(new Profile(
                new Godot(repository, "refs/heads/main", commits[0], "unused", "preset"),
                new TestSpec("ui", "git", ["--version"]), device.DeviceId, "cloud",
                AllowGitHubSource: true), Settings.Json)!.AsObject();
            if (configured.HasValue) json["includeRepositoryPaths"] = configured.Value;
            else json.Remove("includeRepositoryPaths");
            var spec = json.Deserialize<Profile>(Settings.Json)!;
            var config = new Settings(1, root.FullName, root.FullName, new() { ["desktop"] = spec });
            var test = new ProfileTest(config, "desktop", spec, reporter, true);
            using var http = new HttpClient();
            var build = Assert.IsType<GitBuild>(spec.BindProduct(config, http));
            var profile = Profile(device, (_, _) => throw new InvalidOperationException()) with
            {
                AllowGitHubSource = true,
                Product = build with { Provider = builder },
                Adapter = async (attempt, context, ct) =>
                {
                    Assert.False(Directory.Exists(builder.Checkout));
                    var report = new LocalReport(Path.Combine(root.FullName, "runs"), attempt.RunId);
                    var path = System.Security.SecurityElement.Escape(Path.Combine(builder.Checkout, "tests", "UI", "MenuTests.cs"));
                    var trx = System.Text.Encoding.UTF8.GetBytes($"""
                        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                          <Results><UnitTestResult outcome="Failed"><Output><ErrorInfo>
                            <StackTrace>{path}(42,3): at MenuTests.SaveSettings()</StackTrace>
                          </ErrorInfo></Output></UnitTestResult></Results>
                          <ResultSummary><Counters total="1"/></ResultSummary>
                        </TestRun>
                        """);
                    await File.WriteAllBytesAsync(Path.Combine(report.DirectoryPath, "ui.trx"), trx, ct);
                    var artifact = new ArtifactReference(attempt.RunId, "ui-test-results", "ui.trx", trx.Length,
                        Convert.ToHexStringLower(SHA256.HashData(trx)));
                    await File.WriteAllBytesAsync(Path.Combine(report.DirectoryPath, "artifacts.json"),
                        JsonSerializer.SerializeToUtf8Bytes(new[] { artifact }, Settings.Json), ct);
                    return await test.ExecuteAsync(attempt, context, ct);
                }
            };
            server.Assignment = Manual with { Trigger = "automatic", Source = new("example/offline-fixture", "refs/heads/main", commits[1]) };
            await Worker(jobs, profile).PollAsync(default);
            var body = server.Submitted;
            Assert.Equal(commits[1], body.GetProperty("commitSha").GetString());
            var location = body.GetProperty("uiCases").GetProperty("failures")[0].GetProperty("location");
            Assert.Equal("MenuTests.cs", location.GetProperty("file").GetString());
            Assert.Equal(42, location.GetProperty("line").GetInt32());
            Assert.Equal(enabled, location.TryGetProperty("repositoryRelativePath", out var relative));
            if (enabled) Assert.Equal("tests/UI/MenuTests.cs", relative.GetString());
            Assert.DoesNotContain("checkout-", body.GetRawText());
            Assert.DoesNotContain("SaveSettings", body.GetRawText());
        });

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
            foreach (var file in root.EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
        root.Delete(true);
    }
}
