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
        var queue = new QaRunOutbox(locks.FullName);
        queue.Prepare(ProfileTest.QaRunV2(envelope), null);
        await Assert.ThrowsAsync<InvalidDataException>(() => queue.SendAsync("abc", client, true, default));
        var artifacts = new ArtifactOutbox(locks.FullName, client);
        var first = await artifacts.SendReviewedAsync("abc", "log", references[0].Sha256);
        await Assert.ThrowsAsync<HttpRequestException>(() => queue.SendAsync("abc", client, false, default));
        await artifacts.SendReviewedAsync("abc", "log", references[1].Sha256);
        using var other = new RunnerCloudClient(endpoint, "another-runner", RunnerPermissions.SubmitRuns, new Source(),
            new Handler(_ => throw new InvalidOperationException("Unexpected request")), locks.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() => queue.SendAsync("abc", other, true, default));
        await new QaRunOutbox(locks.FullName).SendAsync("abc", client, true, default);
        await queue.SendAsync("abc", client, true, default);
        Assert.Equal(2, posts.Count);
        Assert.Equal(posts[0], posts[1]);
        var body = JsonSerializer.Deserialize<JsonElement>(posts[1]);
        Assert.Equal(first, Assert.Single(body.GetProperty("artifacts").EnumerateArray()).GetString());
        Assert.Equal(27, body.GetProperty("exitCode").GetInt32());
        Assert.DoesNotContain("private-", body.GetRawText());
        Assert.Equal(stored, await File.ReadAllBytesAsync(Path.Combine(report.DirectoryPath, "envelope.json")));
    }
}
