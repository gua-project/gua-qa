// The optional local Worker fixture provisions a disposable project and job. This test consumes only that job.
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gua.Execution;
using Gua.Execution.Cloud;
using Gua.QA.Runner;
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
        string Job, string VideoPath, string CertificateSha256, string CommitSha);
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
