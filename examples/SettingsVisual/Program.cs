using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Testing;
using Gua.Testing.Godot;
using Gua.Testing.Visual;

static string Required(string name) => Environment.GetEnvironmentVariable(name) ??
    throw new InvalidOperationException("Missing " + name);
var output = Required("GUA_QA_OUTPUT");
var runId = Required("GUA_QA_RUN_ID");
var images = Path.Combine(output, "visual");
var plan = JsonSerializer.Deserialize<Point[]>(File.ReadAllText(Required("GUA_QA_VISUAL_PLAN")),
    new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidDataException("Missing visual plan.");
if (!plan.Select(p => p.Id).SequenceEqual(["title", "settings-open", "pause-menu"]))
    throw new InvalidDataException("The profile must declare title, settings-open and pause-menu in scenario order.");
var active = plan[0];
string stage = "unreachable";
var artifacts = new Dictionary<string, object>();
int exit = 0;
try
{
    int port = int.Parse(args.Single());
    using var game = Process.GetProcessById(int.Parse(Required("GUA_QA_PROCESS_ID")));
    using var context = new GuaRemoteContext($"ws://127.0.0.1:{port}", TimeSpan.FromSeconds(3));
    var timeout = TimeSpan.FromSeconds(15);
    var startup = Stopwatch.StartNew();
    while (true)
    {
        if (game.HasExited) throw new InvalidOperationException("The game exited before opening its bridge.");
        try { context.GetContextStatus(); break; }
        catch (WebSocketException) when (startup.Elapsed < timeout) { await Task.Delay(100); }
    }

    foreach (var point in plan)
    {
        active = point;
        stage = "unreachable";
        switch (point.Id)
        {
            case "title":
                GuaAssertions.WaitForVisible(context, $"open-settings-{game.Id}", timeout);
                break;
            case "settings-open":
                GuaAssertions.GetById(context, $"open-settings-{game.Id}").Click();
                GuaAssertions.WaitForVisible(context, "settings-ready", timeout);
                break;
            case "pause-menu":
                GuaAssertions.WaitForVisible(context, "start-game", timeout).Click();
                GuaAssertions.WaitForVisible(context, "pause-game", timeout).Click();
                GuaAssertions.WaitForVisible(context, "pause-ready", timeout);
                break;
        }
        stage = "capture_failed";
        var ready = context.GetContextStatus();
        var frame = context.CaptureScreenshot(timeout, afterFrameSequence: ready.FrameSequence);
        if (frame.SessionEpoch != ready.SessionEpoch || frame.FrameSequence <= ready.FrameSequence)
            throw new InvalidOperationException("The capture did not follow the checkpoint.");
        var destination = Path.Combine(images, "check-" + point.Id);
        try
        {
            await GuaVisualAssertions.ExpectScreenshotAsync(context, point.Name, new()
            {
                BaselineDirectory = Required("GUA_QA_BASELINE_DIRECTORY"),
                BaselineVariant = point.Variant, FailureDirectory = destination
            });
        }
        catch (InvalidOperationException) when (ComparisonCompleted(destination))
        {
            exit = 1;
        }
        await RecordArtifacts(destination);
    }
}
catch (Exception e)
{
    var directory = Directory.CreateDirectory(Path.Combine(images, "check-" + active.Id));
    await File.WriteAllTextAsync(Path.Combine(directory.FullName, stage + ".txt"), e.Message);
    await RecordArtifacts(directory.FullName);
    Console.Error.WriteLine(e.Message);
    exit = 1;
}
return exit;

async Task RecordArtifacts(string directory)
{
    foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
    {
        // Godot includes color metadata. Review and hash a lossless, pixels-only PNG.
        if (Path.GetFileName(file) is "actual.png" or "expected.png")
        {
            var pixels = StbImageSharp.ImageResult.FromMemory(await File.ReadAllBytesAsync(file),
                StbImageSharp.ColorComponents.RedGreenBlueAlpha);
            using var png = File.Create(file);
            new StbImageWriteSharp.ImageWriter().WritePng(pixels.Data, pixels.Width, pixels.Height,
                StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, png);
        }
        using var input = File.OpenRead(file);
        var path = Path.GetRelativePath(output, file).Replace(Path.DirectorySeparatorChar, '/');
        artifacts[path] = new { runId, kind = Path.GetExtension(file) == ".png" ? "image" : "comparison",
            path, bytes = input.Length,
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(input)) };
    }
    var manifest = Path.Combine(output, "artifacts.json");
    await File.WriteAllBytesAsync(manifest + ".tmp", JsonSerializer.SerializeToUtf8Bytes(artifacts.Values));
    File.Move(manifest + ".tmp", manifest, overwrite: true);
}

// Gua.Testing.Visual 1.4.2 signals a completed mismatch with an exception.
// Continue only when the library actually wrote a comparison with a known failure reason.
static bool ComparisonCompleted(string directory)
{
    if (!Directory.Exists(directory)) return false;
    var result = Directory.GetFiles(directory, "comparison.json", SearchOption.AllDirectories);
    if (result is not [var file]) return false;
    using var record = JsonDocument.Parse(File.ReadAllText(file));
    return record.RootElement.GetProperty("reason").GetString() is
        "baseline_missing" or "dimension_mismatch" or "pixel_difference";
}

internal sealed record Point(string Id, string Name, string Variant);
