using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.QA.Cli;
using Gua.Reporting;
using Gua.Reporting.Cloud;
using Gua.Testing.Godot;
using SettingsVisual;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed partial class RunnerClientTests
{
    private const string Button = """{"id":"ok","visible":true,"enabled":false,"bounds":{"x":1,"y":0.25,"w":2,"h":1.25}}""";
    private static readonly VisualTarget Disabled = new("ok", "disabled", 4, 3);
    private static readonly VisualViewport View = new(4, 2, 1, 2, 8, 4);
    private static VisualCrop Locate(string nodes) =>
        ComponentCapture.Locate("{\"nodes\":[" + nodes + "]}", Disabled, 10, 8, View);

    [Fact]
    public void ScaledOffsetAndFractionalEdgesExcludeBackgroundButIncludeInsideChanges()
    {
        var crop = Locate(Button);
        Assert.Equal(new VisualCrop(3, 2, 4, 3), crop);
        var wide = ComponentCapture.Locate("{\"nodes\":[" + Button + "]}", Disabled with { Width = 6, Height = 4 },
            18, 8, new(4, 2, 3, 1, 12, 5));
        Assert.Equal(new VisualCrop(6, 1, 6, 4), wide);
        var rgba = new byte[10 * 8 * 4];
        byte[] Capture()
        {
            using var stream = new MemoryStream();
            new StbImageWriteSharp.ImageWriter().WritePng(rgba, 10, 8,
                StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, stream);
            return ComponentCapture.CropPng(new GuaScreenshot("data:image/png;base64," +
                Convert.ToBase64String(stream.ToArray()), 10, 8), crop);
        }
        var first = Capture();
        rgba[4 * (10 * 2 + 2)] = 255;
        rgba[4 * (10 * 4 + 7)] = 255;
        Assert.Equal(first, Capture());
        rgba[4 * (10 * 4 + 6)] = 255;
        Assert.NotEqual(first, Capture());
    }

    [Fact]
    public void MissingDuplicateHiddenInvalidBoundsAndWrongStateNeverFallBackToScreen()
    {
        void Fails(string nodes, string reason) =>
            Assert.Equal(reason, Assert.Throws<TargetException>(() => Locate(nodes)).Message);
        Fails("", "target_missing");
        Fails($"{Button},{Button}", "target_ambiguous");
        Fails(Button.Replace("true", "false"), "target_hidden");
        Fails(Button.Replace("false", "true"), "target_state_mismatch");
        Fails(Button.Replace("\"x\":1", "\"x\":-1"), "target_out_of_bounds");
        Fails(Button.Replace("\"x\":1", "\"x\":3"), "target_out_of_bounds");
        Fails(Button.Replace("\"w\":2", "\"w\":1"), "target_size_mismatch");
        Assert.Throws<InvalidDataException>(() => new VisualCrop(0, 0, 10, 8).Validate(10, 8));
        Assert.Throws<InvalidDataException>(() => new VisualCrop(int.MaxValue, 0, 2, 1).Validate(10, 8));
    }

    [Fact]
    public void SameCheckpointNameHasDistinctComponentStateAndScreenBaselines()
    {
        var point = new CheckpointSpec("test", Target: Disabled);
        var scene = new VisualScenario("desktop", 10, 8, [point], Viewport: View);
        var key = scene.Baseline(point);
        Assert.Equal((4, 3), (key.Width, key.Height));
        Assert.NotEqual(key.Name, scene.Baseline(new("test")).Name);
        Assert.NotEqual(key.Name, scene.Baseline(point with { Target = Disabled with { State = "normal" } }).Name);
        Assert.NotEqual(key.Name, scene.Baseline(point with { Target = Disabled with { Id = "cancel" } }).Name);
        Assert.NotEqual(key.Name, (scene with { Width = 20 }).Baseline(point).Name);
        Assert.NotEqual(key, (scene with { Environment = "other" }).Baseline(point));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task FullScreenExpectedUsesOnlyItsOwnSavedBaselineWhenExpectedPngIsAbsent(bool hasBaseline, bool hasExpected)
    {
        var report = new LocalReport(Path.Combine(locks.FullName, "runs"), "abc");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGMIAAAAUgBR9yHZtwAAAABJRU5ErkJggg==");
        var sha = Convert.ToHexStringLower(SHA256.HashData(png));
        ArtifactReference Write(string kind, string path)
        {
            var file = Path.Combine(report.DirectoryPath, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, png);
            return new("abc", kind, path, png.Length, sha);
        }
        List<ArtifactReference> files = [Write("image", "visual/check-menu/actual.png")];
        if (hasExpected) files.Add(Write("image", "visual/check-menu/expected.png"));
        var point = new VisualCheckpoint("menu", "pc", 1, 1, "passed", "matched", 0, sha, files);
        // Identical pixels in another checkpoint or environment do not identify this baseline.
        List<ArtifactReference> artifacts = [.. files, Write("approved-baseline", "baseline/test-title/env-pc.png"),
            Write("approved-baseline", "baseline/test-menu/env-mobile.png")];
        if (hasBaseline) artifacts.Add(Write("approved-baseline", "baseline/test-menu/env-pc.png"));
        var envelope = new ReportEnvelope("abc", "visual", new("desktop", Guid.NewGuid(), "Windows", sha),
            null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "passed", 0, artifacts, VisualCheckpoints: [point]);
        await report.SaveAsync(envelope);
        var artifact = Guid.NewGuid();
        int reservations = 0, associations = 0;
        using var client = Client(RunnerPermissions.SubmitRuns, async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/token")) return Grant("runs:write");
            if (path.EndsWith("/runs")) return Json(new { runId = "abc" });
            if (path.EndsWith("/artifacts"))
            {
                reservations++;
                return Json(new { state = "ready", id = artifact });
            }
            Assert.EndsWith("/runs/abc/visual-checkpoints/menu/images/expected", path);
            Assert.Equal(artifact, (await request.Content!.ReadFromJsonAsync<JsonElement>()).GetProperty("artifact").GetGuid());
            associations++;
            return new(HttpStatusCode.OK);
        });
        var queue = new RunOutbox(locks.FullName);
        queue.PrepareQa(ProfileTest.QaRunV2(envelope), null);
        await queue.SendQaAsync("abc", client, false, default);
        var outbox = new ArtifactOutbox(locks.FullName, client);
        Task<string> Send(string digest) => outbox.SendReviewedVisualAsync("abc", "menu", "expected", digest);
        await Assert.ThrowsAsync<InvalidDataException>(() => Send(new string('a', 64)));
        if (hasBaseline || hasExpected) Assert.Equal(artifact.ToString(), await Send(sha));
        else await Assert.ThrowsAsync<InvalidDataException>(() => Send(sha));
        Assert.Equal(hasBaseline || hasExpected ? (1, 1) : (0, 0), (reservations, associations));
    }

    [Fact]
    public async Task VisualTransmissionBindsOnlyReviewedRoleAndRetriesLostAssociationWithoutChangingRun()
    {
        var report = new LocalReport(Path.Combine(locks.FullName, "runs"), "abc");
        var target = new VisualTarget("ok", "disabled", 1, 1);
        var point = new CheckpointSpec("confirm", Target: target);
        var scene = new VisualScenario("desktop", 10, 8, [point]);
        var directory = Directory.CreateDirectory(Path.Combine(report.DirectoryPath, "visual/check-confirm"));
        var key = scene.Baseline(point);
        ArtifactReference Write(string name, byte[] content)
        {
            File.WriteAllBytes(Path.Combine(directory.FullName, name), content);
            return new("abc", name.EndsWith(".png", StringComparison.Ordinal) ? "image" : "comparison",
                "visual/check-confirm/" + name, content.Length, Convert.ToHexStringLower(SHA256.HashData(content)));
        }
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGMIAAAAUgBR9yHZtwAAAABJRU5ErkJggg==");
        var actual = Write("actual.png", png);
        var metadata = Write("target.json", JsonSerializer.SerializeToUtf8Bytes(
            new VisualCapture("ok", "disabled", 10, 8, new(2, 3, 1, 1)), JsonSerializerOptions.Web));
        var comparison = Write("comparison.json", JsonSerializer.SerializeToUtf8Bytes(new
        {
            name = "test-" + key.Name, variant = "env-desktop", width = 1, height = 1,
            matched = false, differentPixels = 0, reason = "baseline_missing"
        }));
        VisualCheckpoint[] Read(params ArtifactReference[] files) =>
            VisualScenarioReport.Read(report, scene, files, [], new Dictionary<string, BaselineSupply>
                { ["confirm"] = new(null, null, null, "unapproved") });
        Assert.Throws<InvalidDataException>(() => Read(actual, comparison));
        Assert.Throws<InvalidDataException>(() => Read(actual, comparison, metadata, Write("extra.png", png)));
        var wrongSize = png.ToArray();
        wrongSize[19] = 10;
        Assert.Throws<InvalidDataException>(() => Read(actual, comparison, metadata, Write("diff.png", wrongSize)));
        Assert.Throws<InvalidDataException>(() => Read(Write("actual.png", wrongSize), comparison, metadata));
        Write("actual.png", png);
        var original = File.ReadAllBytes(Path.Combine(directory.FullName, "comparison.json"));
        var impossible = Write("comparison.json", JsonSerializer.SerializeToUtf8Bytes(new
        {
            name = "test-" + key.Name, variant = "env-desktop", width = 1, height = 1,
            matched = false, differentPixels = 2, reason = "baseline_missing"
        }));
        Assert.Throws<InvalidDataException>(() => Read(actual, impossible, metadata));
        Write("comparison.json", original);
        var checkpoints = Read(actual, comparison, metadata);
        Assert.Equal(actual, checkpoints[0].Images!.Actual);
        var envelope = new ReportEnvelope("abc", "visual", new("desktop", Guid.NewGuid(), "Windows", new string('0', 64)),
            null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "failed", 1, [actual, comparison, metadata], VisualCheckpoints: checkpoints);
        await report.SaveAsync(envelope);
        var config = new Settings(1, locks.FullName, locks.FullName, []);
        var other = scene with { Checkpoints = [point with { Target = target with { State = "normal" } }] };
        Assert.Throws<InvalidDataException>(() => VisualScenarioReport.Approve(config, "desktop", other, "abc", "confirm", actual.Sha256));
        var projection = ProfileTest.QaRunV2(envelope);
        var component = projection.GetProperty("visualCheckpoints")[0].GetProperty("component");
        Assert.Equal("disabled", component.GetProperty("target").GetProperty("state").GetString());
        Assert.Equal(3, component.GetProperty("crop").GetProperty("y").GetInt32());
        Assert.DoesNotContain("actual.png", projection.GetRawText());
        Assert.DoesNotContain(actual.Sha256, projection.GetRawText());
        var screenOnly = ProfileTest.QaRunV2(envelope with
        {
            VisualCheckpoints = [checkpoints[0] with { Component = null, Images = null }]
        }).GetProperty("visualCheckpoints")[0];
        Assert.False(screenOnly.TryGetProperty("component", out _));
        Assert.False(screenOnly.TryGetProperty("images", out _));
        int associations = 0, reservations = 0;
        var artifact = Guid.NewGuid();
        using var client = Client(RunnerPermissions.SubmitRuns, async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/token")) return Grant("runs:write");
            if (path.EndsWith("/runs")) return Json(new { runId = "abc" });
            if (path.EndsWith("/artifacts"))
            {
                reservations++;
                return Json(new { state = "ready", id = artifact });
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.EndsWith("/runs/abc/visual-checkpoints/confirm/images/actual", path);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>();
            Assert.True(body.GetProperty("reviewedForSecrets").GetBoolean());
            Assert.Equal(artifact, body.GetProperty("artifact").GetGuid());
            if (++associations == 1) throw new HttpRequestException("Lost response");
            return new(HttpStatusCode.OK);
        });
        var queue = new RunOutbox(locks.FullName);
        queue.PrepareQa(projection, null);
        var outbox = new ArtifactOutbox(locks.FullName, client);
        Task<string> Send(string role) => outbox.SendReviewedVisualAsync("abc", "confirm", role, actual.Sha256);
        await Assert.ThrowsAsync<InvalidDataException>(() => outbox.SendReviewedAsync("abc", "image", actual.Sha256));
        await Assert.ThrowsAsync<InvalidDataException>(() => Send("actual"));
        await queue.SendQaAsync("abc", client, false, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => Send("expected"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Send("diff"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            outbox.SendReviewedVisualAsync("abc", "confirm", "actual", new string('a', 64)));
        var local = Path.Combine(report.DirectoryPath, "envelope.json");
        var saved = File.ReadAllText(local);
        File.WriteAllText(local, saved.Replace("\"disabled\"", "\"normal\""));
        await Assert.ThrowsAsync<InvalidDataException>(() => Send("actual"));
        // Even with a consistent local digest and manifest, never transmit a
        // full frame under the crop authorized by the frozen Run.
        using var stream = new MemoryStream();
        new StbImageWriteSharp.ImageWriter().WritePng(new byte[10 * 8 * 4], 10, 8,
            StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, stream);
        ArtifactContent.Validate("abc", "image", stream.ToArray());
        var frame = Write("actual.png", stream.ToArray());
        var replacement = envelope with
        {
            Artifacts = [frame, comparison, metadata],
            VisualCheckpoints = [checkpoints[0] with { Artifacts = [frame, comparison, metadata], Images = new(frame) }]
        };
        File.WriteAllText(local, JsonSerializer.Serialize(replacement, JsonSerializerOptions.Web));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            outbox.SendReviewedVisualAsync("abc", "confirm", "actual", frame.Sha256));
        Write("actual.png", png);
        File.WriteAllText(local, saved);
        Assert.Equal(0, reservations);
        await Assert.ThrowsAsync<HttpRequestException>(() => Send("actual"));
        await new ArtifactOutbox(locks.FullName, client).RetryAsync();
        Assert.Equal(artifact.ToString(), await Send("actual"));
        Assert.Equal((2, 2), (reservations, associations));
        Assert.Equal("failed", (await report.ReadEnvelopeAsync()).Status);
        Assert.False(Directory.Exists(Path.Combine(locks.FullName, "baselines")));
    }
}
