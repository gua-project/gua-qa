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
