using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Reporting;
using Gua.Reporting.Cloud;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed partial class RunnerClientTests
{
    [Fact]
    public async Task LostPutResponseCanResumeAfterRestartWithoutChangingRunOrSendingChangedBytes()
    {
        int uploads = 0, reservations = 0, completions = 0;
        byte[] summary = """{"runId":"abc","status":"Passed","reason":"GoalSatisfied","origin":"Condition","postProcessingComplete":true}"""u8.ToArray();
        string sha = Convert.ToHexStringLower(SHA256.HashData(summary));
        var report = new LocalReport(Path.Combine(locks.FullName, "runs"), "abc");
        string file = Path.Combine(report.DirectoryPath, "summary.json");
        await File.WriteAllBytesAsync(file, summary);
        await report.SaveAsync(new("abc", "playtest", new("local", Guid.NewGuid(), "Windows", new string('0', 64)), null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "passed", 0, [new("abc", "report", "summary.json", summary.Length, sha)]));
        string envelope = Path.Combine(report.DirectoryPath, "envelope.json");
        byte[] saved = await File.ReadAllBytesAsync(envelope);
        using var client = Client(RunnerPermissions.SubmitRuns, async request =>
        {
            switch (request.RequestUri!.Segments.Last())
            {
                case "token": return Grant("runs:write");
                case "artifacts":
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal(sha, body.GetProperty("sha256").GetString());
                    reservations++;
                    return Json(new { state = uploads == 0 ? "reserved" : "writing", id = "id", uploadToken = "upload" });
                case "id":
                    Assert.Equal(HttpMethod.Put, request.Method);
                    Assert.Equal("upload", request.Headers.Authorization!.Parameter);
                    Assert.Equal(summary, await request.Content!.ReadAsByteArrayAsync());
                    uploads++;
                    throw new HttpRequestException("Lost PUT response");
                case "complete":
                    Assert.Equal("access", request.Headers.Authorization!.Parameter);
                    completions++;
                    return new(HttpStatusCode.NoContent);
                default: throw new InvalidOperationException();
            }
        });
        var outbox = new ArtifactOutbox(locks.FullName, client);
        await Assert.ThrowsAsync<HttpRequestException>(() => outbox.SendReviewedAsync("abc", "report", sha));
        await File.WriteAllBytesAsync(file, new byte[summary.Length]);
        var reopened = new ArtifactOutbox(locks.FullName, client);
        await Assert.ThrowsAsync<IOException>(() => reopened.RetryAsync());
        Assert.Equal(1, reservations);
        await File.WriteAllBytesAsync(file, summary);
        await reopened.RetryAsync();
        Assert.Equal("id", await reopened.SendReviewedAsync("abc", "report", sha));
        await reopened.RetryAsync();
        Assert.Equal((2, 1, 1), (reservations, uploads, completions));
        Assert.Equal(saved, await File.ReadAllBytesAsync(envelope));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryContinuesAfterHttpTimeoutButStopsOnCallerCancellation(bool cancelBatch)
    {
        using var stop = new CancellationTokenSource();
        bool offline = true;
        int attempts = 0;
        using var client = Client(RunnerPermissions.SubmitRuns, request =>
        {
            if (offline) throw new HttpRequestException("Offline");
            if (request.RequestUri!.Segments.Last() == "token") return Task.FromResult(Grant("runs:write"));
            if (++attempts == 1)
            {
                if (cancelBatch) stop.Cancel();
                throw new TaskCanceledException();
            }
            return Task.FromResult(Json(new { state = "ready", id = "received" }));
        });
        var outbox = new ArtifactOutbox(locks.FullName, client);
        foreach (string runId in new[] { "first", "second" })
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { runId, status = "Passed", reason = "GoalSatisfied",
                origin = "Condition", postProcessingComplete = true });
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var report = new LocalReport(Path.Combine(locks.FullName, "runs"), runId);
            await File.WriteAllBytesAsync(Path.Combine(report.DirectoryPath, "summary.json"), bytes);
            await report.SaveAsync(new(runId, "playtest", new("local", Guid.NewGuid(), "Windows", new string('0', 64)),
                null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "passed", 0,
                [new(runId, "report", "summary.json", bytes.Length, sha)]));
            await Assert.ThrowsAsync<HttpRequestException>(() => outbox.SendReviewedAsync(runId, "report", sha));
        }

        offline = false;
        if (cancelBatch)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => outbox.RetryAsync(stop.Token));
            Assert.Equal(1, attempts);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => outbox.RetryAsync(stop.Token));
            Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
            Assert.Equal(2, attempts);
        }
        // Only the entries still pending should need a new reservation.
        await outbox.RetryAsync();
        Assert.Equal(3, attempts);
    }

    [Fact]
    public void ProjectsOnlySequenceAndLevelBeforeReview()
    {
        var raw = """[{"level":"warn","sequence":3,"message":"synthetic token"},{"sequence":7,"level":"info","message":"private path"}]"""u8.ToArray();
        using var logs = JsonDocument.Parse(raw);
        byte[] shareable = ShareableLog.FromGuaLogs(logs.RootElement);
        Assert.Equal("""[{"sequence":3,"level":"warn"},{"sequence":7,"level":"info"}]"""u8.ToArray(), shareable);
        ArtifactContent.Validate("abc", "log", shareable);
        Assert.Throws<InvalidDataException>(() => ArtifactContent.Validate("abc", "log", raw));
    }

    [Theory]
    [InlineData("""[{"level":"warn","sequence":1}]""")]
    [InlineData("""[{"sequence":1,"level":"private"}]""")]
    [InlineData("""[{"sequence":2,"level":"info"},{"sequence":1,"level":"warn"}]""")]
    [InlineData("""[{"sequence":9007199254740992,"level":"info"}]""")]
    public void RejectsNonCanonicalOrInvalidLog(string json) =>
        Assert.Throws<InvalidDataException>(() => ArtifactContent.Validate("abc", "log", System.Text.Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void ReviewPngAllowsPixelsAndRejectsMetadataOrInvalidScanlines()
    {
        // Synthetic one-pixel grayscale PNG and a valid ancillary text chunk.
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGMIAAAAUgBR9yHZtwAAAABJRU5ErkJggg==");
        byte[] text = Convert.FromBase64String("AAAADXRFWHRvd25lcgBwcml2YXRl5aXH4A==");
        ArtifactContent.Validate("run", "image", png);
        byte[] metadata = [.. png[..^12], .. text, .. png[^12..]];
        Assert.Throws<InvalidDataException>(() => ArtifactContent.Validate("run", "image", metadata));
        byte[] excess = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAADElEQVR4nGNgGFgAAACAAAH0EuoZAAAAAElFTkSuQmCC");
        Assert.Throws<InvalidDataException>(() => ArtifactContent.Validate("run", "image", excess));
        byte[] trailing = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAAEUlEQVR4nGMIAAAAUgBRcHJpdmF0ZeX11bIAAAAASUVORK5CYII=");
        Assert.Throws<InvalidDataException>(() => ArtifactContent.Validate("run", "image", trailing));
        byte[] truncated = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACUlEQVR4nGMIAAAAUgBM5JrjAAAAAElFTkSuQmCC");
        Assert.Throws<InvalidDataException>(() => ArtifactContent.Validate("run", "image", truncated));
        png[29] ^= 1;
        Assert.Throws<InvalidDataException>(() => ArtifactContent.Validate("run", "image", png));
    }

    [Fact]
    public async Task RejectsUnapprovedOrPrivateContentBeforeAnyRequest()
    {
        using var client = Client(RunnerPermissions.SubmitRuns, _ => throw new InvalidOperationException("Unexpected request"));
        byte[] secret = """{"runId":"abc","status":"Passed","reason":"GoalSatisfied","origin":"Condition","postProcessingComplete":true,"secret":"private"}"""u8.ToArray();
        string sha = Convert.ToHexStringLower(SHA256.HashData(secret));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.UploadArtifactAsync("abc", "report", secret, sha, false));
        await Assert.ThrowsAsync<JsonException>(() => client.UploadArtifactAsync("abc", "report", secret, sha, true));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.UploadArtifactAsync("abc", "report", new byte[4097], sha, true));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.UploadArtifactAsync("abc", "log", secret, sha, true));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.UploadArtifactAsync("abc", "video", secret, sha, true));
    }
}
