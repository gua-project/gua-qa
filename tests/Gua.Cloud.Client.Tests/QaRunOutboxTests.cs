using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.QA.Cli;
using Gua.Reporting;
using Gua.Reporting.Cloud;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed partial class RunnerClientTests
{
    [Fact]
    public async Task RunRetryUsesFirstBodyEvenAfterAnotherArtifactIsApproved()
    {
        var report = new LocalReport(Path.Combine(locks.FullName, "runs"), "abc");
        var logs = new[] { """[{"sequence":1,"level":"warn"}]"""u8.ToArray(), """[{"sequence":2,"level":"info"}]"""u8.ToArray() };
        List<ArtifactReference> references = [];
        foreach (var log in logs)
        {
            var path = $"private-{references.Count}.json";
            await File.WriteAllBytesAsync(Path.Combine(report.DirectoryPath, path), log);
            references.Add(new("abc", "log", path, log.Length, Convert.ToHexStringLower(SHA256.HashData(log))));
        }
        var envelope = new ReportEnvelope("abc", "visual", new("desktop", Guid.NewGuid(), "Windows", new string('0', 64)),
            null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "failed", 27, references);
        await report.SaveAsync(envelope);
        var stored = await File.ReadAllBytesAsync(Path.Combine(report.DirectoryPath, "envelope.json"));
        List<byte[]> posts = [];
        using var client = Client(RunnerPermissions.SubmitRuns, async req =>
        {
            if (req.RequestUri!.Segments.Last() == "token") return Grant("runs:write");
            if (req.RequestUri.Segments.Last() == "artifacts") return Json(new { state = "ready", id = Guid.NewGuid() });
            Assert.EndsWith("/runs", req.RequestUri.AbsolutePath);
            posts.Add(await req.Content!.ReadAsByteArrayAsync());
            return posts.Count == 1 ? new(HttpStatusCode.BadGateway) : Json(new { runId = "abc" });
        });
        var queue = new RunOutbox(locks.FullName);
        queue.PrepareQa(ProfileTest.QaRunV2(envelope), null);
        await Assert.ThrowsAsync<InvalidDataException>(() => queue.SendQaAsync("abc", client, true, default));
        var artifacts = new ArtifactOutbox(locks.FullName, client);
        var first = await artifacts.SendReviewedAsync("abc", "log", references[0].Sha256);
        await Assert.ThrowsAsync<HttpRequestException>(() => queue.SendQaAsync("abc", client, false, default));
        await artifacts.SendReviewedAsync("abc", "log", references[1].Sha256);
        using var other = new RunnerCloudClient(endpoint, "another-runner", RunnerPermissions.SubmitRuns, new Source(),
            new Handler(_ => throw new InvalidOperationException("Unexpected request")), locks.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() => queue.SendQaAsync("abc", other, true, default));
        await new RunOutbox(locks.FullName).SendQaAsync("abc", client, true, default);
        await queue.SendQaAsync("abc", client, true, default);
        Assert.Equal(2, posts.Count);
        Assert.Equal(posts[0], posts[1]);
        var body = JsonSerializer.Deserialize<JsonElement>(posts[1]);
        Assert.Equal(first, Assert.Single(body.GetProperty("artifacts").EnumerateArray()).GetString());
        Assert.Equal(27, body.GetProperty("exitCode").GetInt32());
        Assert.DoesNotContain("private-", body.GetRawText());
        Assert.Equal(stored, await File.ReadAllBytesAsync(Path.Combine(report.DirectoryPath, "envelope.json")));
    }

    [Fact]
    public async Task SummaryRetryRequiresCurrentConsentAndKeepsOriginalBodyAfterLostResponse()
    {
        var report = new LocalReport(locks.FullName, "abc");
        await report.SaveAsync(new("abc", "playtest", new("desktop", Guid.NewGuid(), "Windows", new string('0', 64)),
            null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "passed", 0, []));
        var envelopePath = Path.Combine(report.DirectoryPath, "envelope.json");
        var saved = File.ReadAllBytes(envelopePath);
        List<byte[]> posts = [];
        MemoryStream? lease = null;
        using var client = Client(RunnerPermissions.SubmitRuns, async req =>
        {
            Assert.True(lease?.CanRead);
            if (req.RequestUri!.Segments.Last() == "token") return Grant("runs:write");
            Assert.EndsWith("/runs", req.RequestUri.AbsolutePath);
            posts.Add(await req.Content!.ReadAsByteArrayAsync());
            if (posts.Count == 1) throw new HttpRequestException("Lost acknowledgement");
            return Json(new { runId = "abc" });
        });
        string? current = "policy-1";
        Task<IAsyncDisposable?> Authorize(JsonElement body, string key, CancellationToken token)
        {
            Assert.Equal(1, body.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("policy-1", key);
            return Task.FromResult<IAsyncDisposable?>(current == key ? lease = new MemoryStream() : null);
        }
        RunOutbox Open() => new(locks.FullName, locks.FullName);
        var summary = JsonSerializer.SerializeToElement(new { schemaVersion = 1, runId = "abc", result = new { status = "Passed" } });
        Open().PrepareSummary(summary, client.RegistrationKey, current);
        await Assert.ThrowsAsync<HttpRequestException>(() => Open().SendSummaryAsync("abc", client, Authorize));
        Assert.False(lease?.CanRead);
        Assert.Equal("abc", Assert.Single(Open().PendingSummaryIds(client.RegistrationKey)));
        Assert.Throws<IOException>(() => Open().PrepareSummary(summary, client.RegistrationKey, "changed"));
        using var other = new RunnerCloudClient(endpoint, "other", RunnerPermissions.SubmitRuns, new Source(),
            new Handler(_ => throw new InvalidOperationException("Unexpected request")), locks.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() => Open().SendSummaryAsync("abc", other, Authorize));
        foreach (var policy in new[] { null, "policy-2" })
        {
            current = policy;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open().SendSummaryAsync("abc", client, Authorize));
        }
        var path = Path.Combine(locks.FullName, "summary-outbox", "abc.json");
        var snapshot = File.ReadAllText(path);
        File.WriteAllText(path, snapshot.Replace("Passed", "Failed"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Open().SendSummaryAsync("abc", client, Authorize));
        File.WriteAllText(path, snapshot);
        Assert.Single(posts);
        Assert.Contains("Failed", File.ReadAllText(Path.Combine(report.DirectoryPath, "transfer.json")));
        current = "policy-1";
        await Open().SendSummaryAsync("abc", client, Authorize);
        await Open().SendSummaryAsync("abc", client, Authorize);
        Assert.Empty(Open().PendingSummaryIds(client.RegistrationKey));
        Assert.Equal(2, posts.Count);
        Assert.Equal(posts[0], posts[1]);
        Assert.Equal(summary.GetRawText(), System.Text.Encoding.UTF8.GetString(posts[0]));
        Assert.Equal(saved, File.ReadAllBytes(envelopePath));
        Assert.Contains("Submitted", File.ReadAllText(Path.Combine(report.DirectoryPath, "transfer.json")));
    }

    [Fact]
    public async Task ExistingCliSnapshotCanBeRetriedOnce()
    {
        var report = new LocalReport(Path.Combine(locks.FullName, "runs"), "abc");
        await report.SaveAsync(new("abc", "ui", new("desktop", Guid.NewGuid(), "Windows", new string('0', 64)),
            null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "passed", 0, []));
        var posts = 0;
        using var client = Client(RunnerPermissions.SubmitRuns, req =>
        {
            if (req.RequestUri!.Segments.Last() == "token") return Task.FromResult(Grant("runs:write"));
            posts++;
            return Task.FromResult(Json(new { runId = "abc" }));
        });
        var queue = Directory.CreateDirectory(Path.Combine(locks.FullName, "run-outbox"));
        File.WriteAllText(Path.Combine(queue.FullName, "abc.json"), JsonSerializer.Serialize(new
        {
            Registration = client.RegistrationKey, Frozen = true, Delivered = false, Body = new { runId = "abc", schemaVersion = 2 }
        }));
        for (int i = 0; i < 2; i++) await new RunOutbox(locks.FullName).SendQaAsync("abc", client, true, default);
        Assert.Equal(1, posts);
    }
}
