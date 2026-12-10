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
var images = Path.Combine(output, "comparison");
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

    // Only the title button of the process launched for this Run has this ID.
    GuaAssertions.WaitForVisible(context, $"open-settings-{game.Id}", timeout).Click();
    GuaAssertions.WaitForVisible(context, "settings-ready", timeout);
    var ready = context.GetContextStatus();
    var frame = context.CaptureScreenshot(timeout, afterFrameSequence: ready.FrameSequence);
    if (frame.SessionEpoch != ready.SessionEpoch || frame.FrameSequence <= ready.FrameSequence)
        throw new InvalidOperationException("The capture did not follow the settings transition.");

    // CaptureScreenshot publishes the captured viewport in this context for Visual.
    await GuaVisualAssertions.ExpectScreenshotAsync(context, Required("GUA_QA_BASELINE_NAME"), new()
    {
        BaselineDirectory = Required("GUA_QA_BASELINE_DIRECTORY"),
        BaselineVariant = Required("GUA_QA_BASELINE_VARIANT"),
        FailureDirectory = images
    });
}
catch (Exception e)
{
    Directory.CreateDirectory(images);
    await File.WriteAllTextAsync(Path.Combine(images, "failure.txt"), e.Message);
    Console.Error.WriteLine(e.Message);
    exit = 1;
}
var artifacts = new List<object>();
if (Directory.Exists(images))
{
    foreach (string file in Directory.EnumerateFiles(images, "*", SearchOption.AllDirectories))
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
        artifacts.Add(new { runId, kind = Path.GetExtension(file) == ".png" ? "image" : "comparison",
            path = Path.GetRelativePath(output, file).Replace(Path.DirectorySeparatorChar, '/'), bytes = input.Length,
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(input)) });
    }
}
await File.WriteAllBytesAsync(Path.Combine(output, "artifacts.json"), JsonSerializer.SerializeToUtf8Bytes(artifacts));
return exit;
