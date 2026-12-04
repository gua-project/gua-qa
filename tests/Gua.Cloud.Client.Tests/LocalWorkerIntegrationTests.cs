// The optional local Worker fixture provisions a disposable project and job. This test consumes only that job.
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gua.Execution;
using Gua.Execution.Cloud;
using Gua.QA.Runner;
using Gua.QA.Cli;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed class LocalWorkerIntegrationTests
{
    private sealed class WorkerFactAttribute : FactAttribute
    {
        public WorkerFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("GUA_QA_WORKER_FIXTURE") == null)
                Skip = "Requires a disposable local Gua Cloud Worker fixture.";
        }
    }
    private sealed record Fixture(string Origin, string Project, string Runner, string Registration,
        string Job, string? AnalyticsConfig, bool VerifyLog, string? VisualState, string VideoPath, string CertificateSha256, string CommitSha);
    private sealed class Credential(string secret) : IRunnerCredentialSource
    {
        public byte[] Read(RunnerEndpoint endpoint) => Encoding.ASCII.GetBytes(secret);
    }

    [WorkerFact]
    public async Task CompletesOneLocalWorkerJobWithRegisteredRun()
    {
        string path = Environment.GetEnvironmentVariable("GUA_QA_WORKER_FIXTURE")!;
        var f = JsonSerializer.Deserialize<Fixture>(await File.ReadAllTextAsync(path))!;
        var origin = new Uri(f.Origin);
        Assert.Equal("https", origin.Scheme);
        Assert.Equal("127.0.0.1", origin.Host);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            RunnerCloudClient Connect(RunnerPermissions permission) => new(new(f.Origin, f.Project), f.Runner, permission,
                new Credential(f.Registration), new HttpClientHandler
                {
                    AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
                    // Pin only this fixture's loopback leaf. The machine trust store stays untouched.
                    ServerCertificateCustomValidationCallback = (request, leaf, _, errors) =>
                        request.RequestUri?.Authority == origin.Authority && leaf != null &&
                        (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                        leaf.GetCertHashString(HashAlgorithmName.SHA256) == f.CertificateSha256
                }, root.FullName);
            using var jobs = Connect(RunnerPermissions.WorkJobs);
            using var reports = Connect(RunnerPermissions.SubmitRuns);
            if (f.VisualState is {} state)
            {
                string directory = Directory.GetDirectories(Path.Combine(state, "runs")).Single();
                if (f.AnalyticsConfig is {} configPath)
                {
                    var config = Settings.Read(configPath);
                    var baseline = config.Profiles["visual"].Test.Baseline!;
                    string expected = Directory.GetFiles(directory, "expected.png", SearchOption.AllDirectories).Single();
                    new LocalBaselines(state, baseline).Approve(expected, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(expected))));
                    using var http = new HttpClient();
                    foreach (string profileId in new[] { "ui", "visual" })
                    {
                        var testProfile = config.Profiles[profileId];
                        var assignment = new JobAssignment("local", "local", profileId);
                        var runId = Guid.NewGuid().ToString("N");
                        var definition = new LocalJobProfile(f.Project, profileId, new ExecutionHost(Path.Combine(state, "devices"), config.ProductRoot),
                            testProfile.Source.Bind(config, http), new LocalProcessDevice(testProfile.DeviceId!.Value, testProfile.GameArguments!), new StartMode.Launch(),
                            TimeSpan.FromSeconds(60), new ProfileTest(config, profileId, testProfile, reports, false).ExecuteAsync);
                        var outcome = await definition.Prepare(assignment)!(new(assignment, runId), CancellationToken.None);
                        Assert.Equal(profileId == "ui" ? 0 : 1, outcome.ExitCode);
                        Assert.Equal(runId, outcome.RegisteredRunId);
                        if (profileId == "visual") directory = Path.Combine(state, "runs", runId);
                    }
                }
                using var envelope = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, "envelope.json")));
                var diff = envelope.RootElement.GetProperty("artifacts").EnumerateArray().Single(a =>
                    a.GetProperty("kind").GetString() == "image" && a.GetProperty("path").GetString()!.EndsWith("/diff.png"));
                string sha256 = diff.GetProperty("sha256").GetString()!;
                var outbox = new Gua.Reporting.Cloud.ArtifactOutbox(state, reports);
                string id = await outbox.SendReviewedAsync(Path.GetFileName(directory), "image", sha256);
                Assert.Equal(id, await outbox.SendReviewedAsync(Path.GetFileName(directory), "image", sha256));
                var actual = envelope.RootElement.GetProperty("artifacts").EnumerateArray().Single(a =>
                    a.GetProperty("kind").GetString() == "image" && a.GetProperty("path").GetString()!.EndsWith("/actual.png"));
                string actualDigest = actual.GetProperty("sha256").GetString()!;
                string actualId = await outbox.SendReviewedAsync(Path.GetFileName(directory), "image", actualDigest);
                await File.WriteAllBytesAsync(Path.Combine(state, "actual-receipt.json"),
                    JsonSerializer.SerializeToUtf8Bytes(new { artifact = actualId, sha256 = actualDigest }));
                await File.WriteAllBytesAsync(Path.Combine(state, "image-receipt.json"), JsonSerializer.SerializeToUtf8Bytes(new { id, sha256 }));
            }
            Assert.Equal(f.Runner, (await jobs.GetSelfAsync()).Id);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reports.ClaimAsync(JsonSerializer.SerializeToElement(new { })));
            var exe = new FileInfo(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),
                "../../..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
            if (exe.LinkTarget != null) exe = (FileInfo)exe.ResolveLinkTarget(true)!;
            string digest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(exe.FullName)));
            var profile = new LocalJobProfile(f.Project, "phase1", new(Path.Combine(root.FullName, "devices"), exe.DirectoryName!),
                new ExistingProduct(new(exe.Name, exe.Name, digest, f.CommitSha)), new LocalProcessDevice(Guid.NewGuid(), "--list-sdks"),
                new StartMode.Launch(), TimeSpan.FromSeconds(30), async (attempt, context, ct) =>
                {
                    Assert.Equal(f.Job, attempt.Assignment.JobId);
                    int exit = await ((ILaunchedProcessSession)context.Session).WaitForExitAsync(ct);
                    Assert.Equal(0, exit);
                    var runId = attempt.RunId;
                    if (f.VerifyLog)
                    {
                        using var raw = JsonDocument.Parse("""[{"sequence":1,"level":"warn","message":"synthetic private credential"}]""");
                        byte[] log = ShareableLog.FromGuaLogs(raw.RootElement);
                        string sha256 = Convert.ToHexStringLower(SHA256.HashData(log));
                        var local = new Gua.Reporting.LocalReport(Path.Combine(root.FullName, "runs"), runId);
                        await File.WriteAllBytesAsync(Path.Combine(local.DirectoryPath, "shareable.json"), log, ct);
                        await local.SaveAsync(new(runId, "process", new("phase1", context.DeviceId, "Windows", digest),
                            f.CommitSha, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "passed", 0,
                            [new(runId, "log", "shareable.json", log.Length, sha256)]), ct);
                        var outbox = new Gua.Reporting.Cloud.ArtifactOutbox(root.FullName, reports);
                        var logId = await outbox.SendReviewedAsync(runId, "log", sha256, ct);
                        Assert.Equal(logId, await outbox.SendReviewedAsync(runId, "log", sha256, ct));
                        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(path)!, "log-receipt.txt"), logId, ct);
                    }
                    var status = "Passed";
                    var reason = "GoalSatisfied";
                    var result = new { runId, status, reason, origin = "Condition", postProcessingComplete = true };
                    var summary = JsonSerializer.SerializeToUtf8Bytes(result);
                    var sha = Convert.ToHexStringLower(SHA256.HashData(summary));
                    var run = JsonSerializer.SerializeToElement(new { schemaVersion = 1, runId, trigger = "manual",
                        buildId = "fixture", commitSha = context.Product.CommitSha, scenarioId = "phase1", definitionVersion = "1",
                        scenarioSha256 = digest.ToLowerInvariant(), environmentSha256 = digest.ToLowerInvariant(),
                        device = new { id = "desktop", os = "Windows" },
                        result,
                        cli = new { runId, status, reason, exitCode = exit, postProcessingComplete = true },
                        connection = "ready", report = new { sha256 = sha, bytes = summary.Length } });
                    var id = await reports.UploadArtifactAsync(runId, "report", summary, sha, true, ct);
                    Assert.Equal(id, await reports.UploadArtifactAsync(runId, "report", summary, sha, true, ct));
                    byte[] video = await File.ReadAllBytesAsync(f.VideoPath, ct);
                    var movie = await reports.UploadArtifactAsync(runId, "video", video,
                        Convert.ToHexStringLower(SHA256.HashData(video)), true, ct);
                    Assert.NotEqual(id, movie);
                    await reports.SubmitRunAsync(run, ct);
                    return new(exit, runId);
                });
            var worker = new CloudJobWorker(jobs, root.FullName, [profile]);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await worker.PollAsync(limit.Token);
            await worker.PollAsync(limit.Token);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root.FullName, "devices")));
        }
        finally { root.Delete(true); }
    }
}
