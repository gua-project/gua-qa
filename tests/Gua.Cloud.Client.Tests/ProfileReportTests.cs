using System.Text.Json;
using Gua.Execution;
using Gua.Execution.Cloud;
using Gua.QA.Cli;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed class ProfileReportTests
{
    [Fact]
    public async Task FailedCloudSubmissionPreservesSuccessfulAdapterResult()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var deviceId = Guid.NewGuid();
            var hash = new string('a', 64);
            var profile = new Profile(new Existing("game", "game", hash),
                new("playtest", "pwsh", ["-NoProfile", "-Command", "exit 0"]), deviceId, "cloud");
            var settings = new Settings(1, root.FullName, root.FullName, new() { ["desktop"] = profile });
            var test = new ProfileTest(settings, "desktop", profile, null, cloudAssignment: true);
            // The adapter completes its test but omits the summary required for Cloud submission.
            await using var session = new LocalProcessDevice(deviceId).Open();
            var context = new Gua.Execution.ExecutionContext(deviceId, new(root.FullName, "game", hash, null), session);
            await Assert.ThrowsAsync<FileNotFoundException>(() => test.ExecuteAsync(
                new(new JobAssignment("job", "attempt", "desktop"), "run1"), context, CancellationToken.None));
            var directory = Path.Combine(root.FullName, "runs", "run1");
            using var envelope = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "envelope.json")));
            using var transfer = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "transfer.json")));
            Assert.Equal("passed", envelope.RootElement.GetProperty("status").GetString());
            Assert.Equal("attempt", envelope.RootElement.GetProperty("attemptId").GetString());
            Assert.Equal("Failed", transfer.RootElement.GetProperty("status").GetString());
        }
        finally { root.Delete(true); }
    }
}
