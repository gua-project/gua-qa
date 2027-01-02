using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gua.QA.Cli;
using Gua.Reporting;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed class BaselineReviewCommandTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGMIAAAAUgBR9yHZtwAAAABJRU5ErkJggg==");
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("gua-review-");
    private string Config => Path.Combine(root.FullName, "custom.json");
    private string Runs => Path.Combine(root.FullName, "runs");
    private string Cache => Path.Combine(root.FullName, "baselines");
    private readonly Guid device = Guid.NewGuid();
    private readonly VisualBaseline key = new("title", "linux", 1, 1);
    private readonly ReportEnvironment environment;
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private string? previewPath;
    private string? code;

    public BaselineReviewCommandTests()
    {
        environment = new("desktop", device, "test", new string('0', 64));
        Configure(new("visual", Config, Baseline: key));
    }

    public void Dispose() => root.Delete(true);

    private void Configure(TestSpec test)
    {
        var profile = new Profile(new Existing("game", "game", new string('a', 64)), test, device);
        var settings = new Settings(1, root.FullName, root.FullName, new() { ["desktop"] = profile });
        File.WriteAllText(Config, JsonSerializer.Serialize(settings, ConfigEdit.OutputJson));
    }

    private static ArtifactReference Write(LocalReport report, string kind, string relative, byte[] content)
    {
        var path = Path.Combine(report.DirectoryPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return new(report.RunId, kind, relative, content.Length, Convert.ToHexStringLower(SHA256.HashData(content)));
    }

    private async Task<LocalReport> SingleAsync(string id, string name = "title", string profile = "desktop",
        string? branch = null, int age = 0)
    {
        var report = new LocalReport(Runs, id);
        var actual = Write(report, "image", "actual.png", Png);
        var comparison = Write(report, "comparison", "comparison.json",
            JsonSerializer.SerializeToUtf8Bytes(new { name = "test-" + name, variant = "env-linux" }));
        VisualCheckpoint[]? points = branch == null ? null :
            [new(name, "linux", 1, 1, "failed", "baseline_missing", 0, null, [actual, comparison], branch)];
        var finished = now.AddMinutes(-age);
        await report.SaveAsync(new(id, "visual", environment with { ProfileId = profile }, null, finished, finished,
            "failed", 1, [actual, comparison], VisualCheckpoints: points));
        return report;
    }

    private class Replies(Func<string?> next) : TextReader
    {
        public override string? ReadLine() => next();
    }

    private Task<int> ReviewAsync(string[] args, Func<string?>? answer = null, Action? duringReview = null)
    {
        var prompts = new CliPrompts(new Replies(answer ?? (() => code)), TextWriter.Null);
        return BaselineReviewCommand.ExecuteAsync(["--config", Config, .. args], default, prompts, path =>
        {
            previewPath = path;
            string html = File.ReadAllText(path);
            Assert.Contains("data:image/png;base64," + Convert.ToBase64String(Png), html);
            Assert.Contains("default-src 'none'", html);
            Assert.DoesNotContain("<script", html);
            code = Regex.Match(html, @"<strong>([0-9]{6})</strong>").Groups[1].Value;
            Assert.Equal(6, code.Length);
            duringReview?.Invoke();
        });
    }

    [Fact]
    public async Task LatestMatchingRunCanBeReviewedAndPublishedLocally()
    {
        await SingleAsync("other", profile: "another");
        await SingleAsync("latest", age: 1);
        await SingleAsync("older", name: "wrong", age: 2);
        Assert.Equal(0, await ReviewAsync([]));
        Assert.NotNull(previewPath);
        Assert.False(File.Exists(previewPath));
        var pointer = Assert.Single(Directory.GetFiles(Cache, "current", SearchOption.AllDirectories));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Png));
        Assert.Equal(digest, File.ReadAllText(pointer));
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(pointer)!, digest + ".png")));
    }

    [Fact]
    public async Task NoTerminalOrExplicitApprovalMeansNoPublication()
    {
        await SingleAsync("shot");
        Assert.Equal(2, await BaselineReviewCommand.ExecuteAsync(["--config", Config], default, new(null, TextWriter.Null)));
        Assert.Equal(4, await ReviewAsync([], () => ""));
        Assert.False(File.Exists(previewPath));
        Assert.Equal(2, await ReviewAsync([], () => "yes"));
        Assert.False(File.Exists(previewPath));
        Assert.False(Directory.Exists(Cache));
    }

    [Fact]
    public async Task WrongRunBranchNameOrProfileIsRejectedBeforeOpeningPreview()
    {
        await SingleAsync("other", profile: "another");
        await SingleAsync("mismatch", name: "wrong");
        await SingleAsync("branch", branch: "main");
        Assert.Equal(2, await ReviewAsync(["--run", "missing"]));
        Assert.False(Directory.Exists(Path.Combine(Runs, "missing")));
        Assert.Equal(2, await ReviewAsync(["desktop", "--run", "other"]));
        Assert.Equal(2, await ReviewAsync(["--run", "mismatch"]));
        Assert.Equal(2, await ReviewAsync(["--run", "branch"]));
        Assert.Null(previewPath);
        Assert.False(Directory.Exists(Cache));
        Configure(new("visual", Config, Baseline: key with { BaselineBranch = "main" }));
        Assert.Equal(0, await ReviewAsync(["--run", "branch"]));
    }

    [Theory]
    [InlineData("image")]
    [InlineData("record")]
    [InlineData("config")]
    [InlineData("role")]
    [InlineData("preview")]
    public async Task ChangesDuringReviewNeverPublish(string changed)
    {
        var report = await SingleAsync("shot");
        string path = report.DirectoryPath;
        int result = await ReviewAsync([], duringReview: () =>
        {
            switch (changed)
            {
                case "preview": File.AppendAllText(previewPath!, "<p>Edited</p>"); break;
                case "image": File.WriteAllBytes(Path.Combine(path, "actual.png"), new byte[Png.Length]); break;
                case "record": File.WriteAllText(Path.Combine(path, "comparison.json"), "{}"); break;
                case "config": Configure(new("visual", Config, Baseline: key with { Environment = "changed" })); break;
                case "role":
                    var file = Path.Combine(path, "envelope.json");
                    var doc = JsonNode.Parse(File.ReadAllText(file))!;
                    doc["artifacts"]![0]!["path"] = "expected.png";
                    File.WriteAllText(file, doc.ToJsonString());
                    break;
            }
        });
        Assert.Equal(2, result);
        Assert.False(File.Exists(previewPath));
        Assert.False(Directory.Exists(Cache));
    }

    [Fact]
    public async Task ScenarioChoiceUsesOnlyTheSelectedActualAndVerifiesItsKey()
    {
        var scene = new VisualScenario("linux", 1, 1, [new("title"), new("settings")]);
        Configure(new("visual", Config, Scenario: scene));
        var report = new LocalReport(Runs, "mixed");
        var a = Write(report, "image", "visual/check-title/actual.png", Png);
        var b = Write(report, "image", "visual/check-settings/actual.png", Png);
        var expected = Write(report, "image", "visual/check-settings/expected.png", [0]);
        VisualCheckpoint[] points = [
            new("title", "wrong", 1, 1, "failed", "baseline_missing", 0, null, [a]),
            new("settings", "linux", 1, 1, "failed", "pixel_difference", 1, expected.Sha256, [b, expected])
        ];
        await report.SaveAsync(new("mixed", "visual", environment, null, now, now, "failed", 1,
            [a, b, expected], VisualCheckpoints: points));
        Assert.Equal(2, await ReviewAsync(["--checkpoint", "title"]));
        Assert.Null(previewPath);
        Assert.Equal(0, await ReviewAsync([], () => code ?? "2"));
        Assert.Single(Directory.GetFiles(Cache, "current", SearchOption.AllDirectories));
        var baseline = new LocalBaselines(root.FullName, scene.Baseline(scene.Checkpoints[1]));
        Assert.Equal(b.Sha256, baseline.Prepare(new(), Path.Combine(root.FullName, "check"), "check")?.Sha256);
    }
}
