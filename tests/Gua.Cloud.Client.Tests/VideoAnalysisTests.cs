using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Gua.QA.Cli.Analysis;
using Gua.Reporting;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed partial class RunnerClientTests
{
    private sealed class MediaFactAttribute : FactAttribute
    {
        public MediaFactAttribute()
        {
            var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
            foreach (var tool in new[] { "ffmpeg", "ffprobe" })
                if (!paths.Any(p => File.Exists(Path.Combine(p, OperatingSystem.IsWindows() ? tool + ".exe" : tool))))
                    Skip = "Install FFmpeg and ffprobe on PATH for the media integration tests.";
        }
    }

    private async Task<PlaytestFixture> VideoRun(string id, bool audio, bool wrongPts = false, bool truncatedAudio = false,
        int seconds = 72)
    {
        // The only action starts a 26-second effect. A flash at 68s occurs outside its default event window.
        var name = Path.Combine(locks.FullName, id + ".mp4");
        var start = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true,
            ArgumentList = { "-v", "error", "-nostdin", "-f", "lavfi", "-i", $"color=black:size=64x48:rate=2:duration={seconds}" }
        };
        if (audio) foreach (var arg in new[] { "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=16000:duration=" +
            (truncatedAudio ? "32" : "72"), "-c:a", "aac" }) start.ArgumentList.Add(arg);
        foreach (var arg in new[] { "-vf", "drawbox=c=blue:t=fill:enable='between(t,2,28)',drawbox=c=red:t=fill:enable='eq(t,68)'",
            "-c:v", "mpeg4", "-bf", "0", "-video_track_timescale", "1000", "-metadata", "title=private-recording", name })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, errors);
        PlaytestIdentity identity = new(id, "menu", "v2", new string('a', 64), "build-" + id,
            new string('b', 64), new string('c', 64));
        var f = new PlaytestFixture(Runs, File.ReadAllBytes(name), identity);
        f.Timeline = f.Timeline with { HasAudio = audio, Frames = Enumerable.Range(0, seconds * 2)
            .Select(i => new PlaytestFrame(i, i * 500 + (wrongPts && i == 1 ? 1 : 0), 1_000_000L + i * 500_000L)).ToArray() };
        var index = PlaytestAsset.From(f.WriteJson("timeline", f.Timeline, f.Timeline.ArtifactId));
        f.Actions = f.Actions with { Timeline = index, Entries = [new("action-1", 3_000_000, "action", "private-action")] };
        PlaytestState State(int n, long us, bool on) => new("state-" + n, us,
            new Dictionary<string, JsonElement> { ["private-state"] = JsonSerializer.SerializeToElement(on) });
        f.States = f.States with { Timeline = index, Entries = [State(1, 1_000_000, false), State(2, 4_000_000, false),
            State(3, 27_000_000, true)] };
        f.WriteJson("actions", f.Actions, f.Actions.ArtifactId);
        f.WriteJson("states", f.States, f.States.ArtifactId);
        var progress = new PlaytestProgress(1, id, "menu", "v2", identity.ScenarioSha256, false, false,
            [new("menu", 1, "achieved", false, 6_000_000, 66_000_000, 2,
                [new(6_000_000, "menu.1"), new(66_000_000, "menu.2")])], Goal: new("private-goal"));
        File.WriteAllBytes(f.PathOf("playtest-progress.json"), JsonSerializer.SerializeToUtf8Bytes(
            new { details = new { playtestProgress = progress } }, JsonSerializerOptions.Web));
        await f.SaveAsync();
        return f;
    }

    private static Handler VideoProvider(List<JsonElement> requests) => new(async request =>
    {
        var json = await request.Content!.ReadFromJsonAsync<JsonElement>();
        requests.Add(json);
        var parts = json.GetProperty("input")[0].GetProperty("content").EnumerateArray().ToArray();
        var labels = parts.Where(p => p.TryGetProperty("text", out _)).Select(p => p.GetProperty("text").GetString()!).ToArray();
        int target = labels.Count(l => l.StartsWith("target ") && l.Contains(" at "));
        int baseline = labels.Count(l => l.StartsWith("baseline ") && l.Contains(" at "));
        bool comparison = target > 0 && baseline > 0;
        bool audio = parts.Any(p => p.GetProperty("type").GetString() == "input_audio");
        int images = target == 0 ? baseline : target;
        Description SceneFor(int first, int last) => new(first, last, "観測", "色の変化", audio ? "持続音" : "",
            "重なりの可能性", comparison ? "色が同じ" : "");
        return images > 10 ? Answer(SceneFor(0, 9), SceneFor(10, images - 1)) : Answer(SceneFor(0, images - 1));
    });

    private async Task VerifyAnalysisVfrAsync(byte[] movie)
    {
        var fixture = new PlaytestFixture(Runs, movie);
        await fixture.SaveAsync();
        List<JsonElement> sent = [];
        var (result, _) = await AnalysisJob.RunAsync(locks.FullName, fixture.Identity.RunId, null,
            Full with { Fps = 10 }, true, FakeByok, default, VideoProvider(sent));
        Assert.True(result.Status == "partial", result.Reason);
        Assert.Equal(2, sent.Count);
        Assert.Equal(new Interval(40_000, 120_000), Assert.Single(result.Target!.Unanalyzed));
        Assert.Equal([0L, 120L, 160L], result.Scenes.SelectMany(s => s.Target!.Frames).Select(f => f.Pts));
        Assert.Contains("unknownRunClock", result.Plan!.Target.Warnings);
        Assert.Contains("unmappedEvents", result.Plan.Target.Warnings);
        Assert.DoesNotContain("open-menu", string.Join("", sent));
        if (Environment.GetEnvironmentVariable("GUA_QA_PLAYTEST_HANDOFF") is {} path)
            await VerifyPreparedRecordingAsync(new DirectoryInfo(path));
    }

    // Optional #99 integration. Keep all outputs and copies under the disposable test root.
    private async Task VerifyPreparedRecordingAsync(DirectoryInfo source)
    {
        var id = source.Name;
        var report = new LocalReport(Runs, id);
        foreach (var relative in new[] { "artifacts.json", "run.json", "primary.json", "completion.json", "result.json",
            "video/movie.mp4", "video/timeline.json", "video/actions.json", "video/states.json", "playtest-progress.json" })
        {
            var path = Path.Combine(source.FullName, relative);
            if (!File.Exists(path)) continue;
            var copy = Path.Combine(report.DirectoryPath, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(path, copy);
        }
        var export = await report.ReadPreparedPlaytestAsync();
        var timeline = export.Evidence.Timeline!;
        List<JsonElement> sent = [];
        var (result, _) = await AnalysisJob.RunAsync(locks.FullName, id, null,
            Full with { Fps = 2 }, true, FakeByok, default, VideoProvider(sent));
        Assert.True(result.Status == "completed" || result is { Status: "partial", Reason: "incompleteCoverage" }, result.Reason);
        Assert.Equal(result.Plan!.Estimate.Requests, sent.Count);
        Assert.Equal(result.Plan.Estimate.Images, result.Scenes.Sum(s => s.Target!.Frames.Length));
        Assert.NotEmpty(result.Scenes);
        var actual = Interval.Merge(result.Scenes.Select(s => s.Target!.Range!.Value));
        Assert.Equal(result.Plan.Target.Selected, actual);
        Assert.Equal(result.Plan.Target.Gaps, result.Target!.Unanalyzed);
        foreach (var frame in result.Scenes.SelectMany(s => s.Target!.Frames))
        {
            Assert.Equal(timeline.Frames[frame.Number].Pts, frame.Pts);
            Assert.Equal(timeline.Frames[frame.Number].RunUs, frame.RunUs);
        }
        foreach (var body in sent)
        {
            Assert.DoesNotContain(id, body.GetRawText());
            Assert.DoesNotContain("input_audio", body.GetRawText());
        }
    }

    [MediaFact]
    public async Task AnalysisSupportsLongEffectsIdleAnomaliesSoundAndTwoRunComparison()
    {
        var target = await VideoRun("target-run", true);
        await VideoRun("reference-run", false);
        var original = File.ReadAllBytes(target.PathOf("result.json"));
        List<JsonElement> requests = [];
        var (result, _) = await AnalysisJob.RunAsync(locks.FullName, "target-run", "reference-run", Full with { Audio = true },
            true, FakeByok, default, VideoProvider(requests));
        Assert.True(result.Status == "completed", result.Reason);
        Assert.Equal("build-target-run", result.Plan!.Target.Identity!.BuildId);
        Assert.Equal("build-reference-run", result.Plan.Baseline!.Identity!.BuildId);
        Assert.Equal(3, requests.Count);
        Assert.Equal(72m, result.Plan.Estimate.AudioSeconds);
        Assert.Empty(result.Target!.Unanalyzed);
        Assert.Empty(result.Baseline!.Unanalyzed);
        Assert.Equal(72_000_000, result.Scenes[^1].Target!.Range!.Value.EndUs);
        Assert.All(result.Scenes, s =>
        {
            Assert.Equal("used", s.Target!.Audio);
            Assert.Equal("absent", s.Baseline!.Audio);
            Assert.Equal(s.Target.Range, s.Baseline.Range);
            Assert.NotEmpty(s.Sound);
            Assert.NotEmpty(s.Difference);
            Assert.NotEmpty(s.Inference);
            Assert.NotEmpty(s.Motion);
        });
        var references = result.Scenes.SelectMany(s => s.Target!.References).ToArray();
        Assert.Contains(references, e => e.Kind == "input" && e.Id == "action-1" && e.MediaUs == 2_000_000);
        Assert.Equal("state-3", Assert.Single(references, e => e.Kind == "state").Id);
        Assert.Equal(new int?[] { 1, 2 }, references.Where(e => e.Kind == "checkpoint").Select(e => e.Occurrence));
        var pixels = new Dictionary<long, byte[]>();
        foreach (var json in requests)
        {
            Assert.Equal("gpt-6.3-astra", json.GetProperty("model").GetString());
            var raw = json.GetRawText();
            foreach (var secret in new[] { "private-", "target-run", "reference-run", "action-1", "state-3", "menu.2", FakeByok })
                Assert.DoesNotContain(secret, raw);
            var parts = json.GetProperty("input")[0].GetProperty("content").EnumerateArray().ToArray();
            var audio = Assert.Single(parts, p => p.GetProperty("type").GetString() == "input_audio");
            Assert.Equal(16000, audio.GetProperty("format").GetProperty("sample_rate").GetInt32());
            var samples = Convert.FromBase64String(audio.GetProperty("audio_url").GetString()!.Split(',')[1]);
            Assert.True(samples.Length > 300_000 && samples.Any(b => b != 0));
            for (int i = 1; i < parts.Length; i++)
            {
                if (!parts[i].TryGetProperty("image_url", out var url)) continue;
                var label = parts[i - 1].GetProperty("text").GetString()!;
                if (!label.StartsWith("target ")) continue;
                var image = Convert.FromBase64String(url.GetString()!.Split(',')[1]);
                pixels.Add(long.Parse(label.Split(' ')[3]), StbImageSharp.ImageResult.FromMemory(image, StbImageSharp.ColorComponents.RedGreenBlue).Data);
            }
        }
        Assert.True(pixels[26_000_000][2] > 200);
        Assert.True(pixels[68_000_000][0] > 200);
        Assert.True(pixels[67_000_000][0] < 10);
        Assert.Equal(original, File.ReadAllBytes(target.PathOf("result.json")));
        Assert.Equal(result.Scenes.Length, ReadResult(result).Result.Scenes.Length);
    }

    [MediaFact]
    public async Task AnalysisKeepsUnpairedEndingsOnTheCorrectSideAndReadsPreparedHandoffs()
    {
        var longRun = await VideoRun("long", true);
        var shortRun = await VideoRun("short", false, seconds: 47);
        File.Delete(longRun.PathOf("envelope.json"));
        var files = Directory.GetFiles(longRun.Report.DirectoryPath).ToDictionary(p => p, File.ReadAllBytes);
        foreach (bool reverse in new[] { false, true })
        {
            List<JsonElement> requests = [];
            var (result, _) = await AnalysisJob.RunAsync(locks.FullName, reverse ? "long" : "short",
                reverse ? "short" : "long", Full with { Audio = true }, true, FakeByok, default, VideoProvider(requests));
            Assert.True(result.Status == "completed", result.Reason);
            var side = (reverse ? result.Plan!.Target : result.Plan!.Baseline)!;
            Assert.Null(side.EnvelopeSha256);
            Assert.Equal(AnalysisJob.Digest(files[longRun.PathOf("artifacts.json")]), side.ManifestSha256);
            Assert.Equal(72, result.Plan!.Estimate.AudioSeconds);
            Assert.Equal(2, result.Plan.Estimate.PairedRequests);
            Assert.Equal(3, requests.Count);
            Assert.Empty(result.Target!.Unanalyzed);
            Assert.Empty(result.Baseline!.Unanalyzed);
            var tail = result.Scenes.Where(s => s.Target == null || s.Baseline == null).ToArray();
            Assert.All(tail, s =>
            {
                Assert.Empty(s.Difference);
                Assert.Null(reverse ? s.Baseline : s.Target);
            });
            var ranges = Interval.Merge(tail.Select(s => (s.Target ?? s.Baseline!).Range!.Value));
            Assert.Equal(new Interval(47_000_000, 72_000_000), Assert.Single(ranges));
            Assert.DoesNotContain(reverse ? "baseline 0 at" : "target 0 at", requests[^1].GetRawText());
        }
        Assert.Equal(files.Keys.Order(), Directory.GetFiles(longRun.Report.DirectoryPath).Order());
        foreach (var (path, bytes) in files) Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.True(File.Exists(shortRun.PathOf("envelope.json")));
    }

    [Fact]
    public void AnalysisLimitsSceneBoundariesToMeasuredSamplesOnBothSides()
    {
        static Selection Frames(params long[] times) =>
            new(0, times.Select((time, index) => new Sample(index, time, time, null)).ToArray());
        var batch = new Batch(new(0, 500), Frames(0, 100, 200, 300, 400), Frames(105, 210, 380));
        Assert.Equal([0, 2, 3], OpenAiAnalysis.SceneStarts(batch));
    }

    [MediaFact]
    public async Task AnalysisOnlyTransmitsSelectedWindowsAndSeparatelyConsentedAudio()
    {
        await VideoRun("select", true);
        List<JsonElement> sent = [];
        var (partial, _) = await AnalysisJob.RunAsync(locks.FullName, "select", null, Full with { Events = ["input"] },
            true, FakeByok, default, VideoProvider(sent));
        Assert.Equal("partial", partial.Status);
        Assert.Equal(new Interval[] { new(62_000_000, 72_000_000) }, partial.Target!.Unanalyzed);
        Assert.Equal("disabled", partial.Plan!.Target.Audio);
        Assert.All(sent, json =>
        {
            Assert.DoesNotContain("input_audio", json.GetRawText());
            Assert.DoesNotContain("68000000 us", json.GetRawText());
        });
        sent.Clear();
        var (narrow, _) = await AnalysisJob.RunAsync(locks.FullName, "select", null, new(["state"], 1, 2, 2, true),
            true, FakeByok, default, VideoProvider(sent));
        Assert.Equal(new Interval[] { new(25_000_000, 28_000_000) }, narrow.Plan!.Target.Selected);
        Assert.Equal(6, narrow.Plan.Estimate.Images);
        var parts = Assert.Single(sent).GetProperty("input")[0].GetProperty("content").EnumerateArray();
        var audio = Assert.Single(parts, p => p.GetProperty("type").GetString() == "input_audio");
        Assert.Equal(96_000, Convert.FromBase64String(audio.GetProperty("audio_url").GetString()!.Split(',')[1]).Length);
    }

    [MediaFact]
    public async Task AnalysisDetectsIncorrectIndexBeforeSendAndMarksMissingAudio()
    {
        await VideoRun("bad-time", false, wrongPts: true);
        List<JsonElement> requests = [];
        var (invalid, _) = await AnalysisJob.RunAsync(locks.FullName, "bad-time", null, Full, true, FakeByok, default,
            VideoProvider(requests));
        Assert.Equal("timelineMismatch", invalid.Reason);
        Assert.Empty(requests);
        await VideoRun("short-audio", true, truncatedAudio: true);
        var (partial, _) = await AnalysisJob.RunAsync(locks.FullName, "short-audio", null, Full with { Audio = true },
            true, FakeByok, default, VideoProvider(requests));
        Assert.Equal("partial", partial.Status);
        Assert.Equal("incomplete", partial.Scenes[^1].Target!.Audio);
        Assert.DoesNotContain("input_audio", requests[^1].GetRawText());
    }
}
