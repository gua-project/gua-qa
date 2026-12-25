using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Core;
using Gua.Reporting;
using Gua.Testing.Godot;
using Gua.Testing.Visual;
using SettingsVisual;

// Isolated fixture for exercising baseline approval, version selection and reviewed transfers.
if (args is ["analysis-game", var marker])
{
    File.AppendAllText(marker, Environment.GetEnvironmentVariable("GUA_QA_OPENAI_API_KEY") == null ? "game\n" : "leaked\n");
    File.WriteAllText(marker + ".ready", "");
    return 0;
}
if (args.Length != 1) return 2;
static string Required(string name) => Environment.GetEnvironmentVariable(name) ??
    throw new InvalidOperationException("Missing " + name);
var output = Required("GUA_QA_OUTPUT");
var runId = Required("GUA_QA_RUN_ID");
var images = Path.Combine(output, "comparison");
byte[] frame = await File.ReadAllBytesAsync(args[0]);
var screenshot = new GuaScreenshot("data:image/png;base64," + Convert.ToBase64String(frame),
    BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(20)));
int exit = 0;
if (Environment.GetEnvironmentVariable("GUA_QA_VISUAL_PLAN") is {} plan)
{
    images = Path.Combine(output, "visual");
    const string tree = """
        {"nodes":[
          {"id":"ok","visible":true,"enabled":false,"bounds":{"x":1,"y":0,"w":1,"h":1}},
          {"id":"hidden","visible":false,"enabled":false,"bounds":{"x":1,"y":0,"w":1,"h":1}},
          {"id":"outside","visible":true,"enabled":false,"bounds":{"x":3,"y":0,"w":1,"h":1}},
          {"id":"duplicate","visible":true,"enabled":false,"bounds":{"x":0,"y":0,"w":1,"h":1}},
          {"id":"duplicate","visible":true,"enabled":false,"bounds":{"x":2,"y":0,"w":1,"h":1}}
        ]}
        """;
    foreach (var point in JsonSerializer.Deserialize<Point[]>(await File.ReadAllBytesAsync(plan), JsonSerializerOptions.Web)!)
    {
        var folder = Directory.CreateDirectory(Path.Combine(images, "check-" + point.Id)).FullName;
        if (point.Target is not {} target) { await Compare(point.Name, point.Variant, folder, frame); continue; }
        try
        {
            var crop = ComponentCapture.Locate(tree, target, point.FrameWidth, point.FrameHeight, point.Viewport);
            await Compare(point.Name, point.Variant, folder, ComponentCapture.CropPng(screenshot, crop));
            await WriteTarget(crop, null);
        }
        catch (TargetException error)
        {
            await WriteTarget(null, error.Message);
            exit = 1;
            break;
        }
        Task WriteTarget(VisualCrop? crop, string? failure) => File.WriteAllBytesAsync(Path.Combine(folder, "target.json"),
            JsonSerializer.SerializeToUtf8Bytes(new VisualCapture(target.Id, target.State, point.FrameWidth, point.FrameHeight,
                crop, failure), JsonSerializerOptions.Web));
    }
}
else await Compare(Required("GUA_QA_BASELINE_NAME"), Required("GUA_QA_BASELINE_VARIANT"), images, frame);

async Task Compare(string name, string variant, string destination, byte[] actual)
{
    using var context = new GuaContext();
    context.SetScreenshot("data:image/png;base64," + Convert.ToBase64String(actual),
        BinaryPrimitives.ReadInt32BigEndian(actual.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(actual.AsSpan(20)));
    try
    {
        await GuaVisualAssertions.ExpectScreenshotAsync(context, name, new()
        {
            BaselineDirectory = Required("GUA_QA_BASELINE_DIRECTORY"),
            BaselineVariant = variant,
            FailureDirectory = destination
        });
    }
    catch (InvalidOperationException e)
    {
        Console.Error.WriteLine(e.Message);
        exit = 1;
    }
}
var artifacts = new List<object>();
if (Directory.Exists(images))
{
    foreach (string file in Directory.EnumerateFiles(images, "*", SearchOption.AllDirectories))
    {
        using var input = File.OpenRead(file);
        artifacts.Add(new { runId, kind = Path.GetExtension(file) == ".png" ? "image" : "comparison",
            path = Path.GetRelativePath(output, file).Replace(Path.DirectorySeparatorChar, '/'), bytes = input.Length,
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(input)) });
    }
}
await File.WriteAllBytesAsync(Path.Combine(output, "artifacts.json"), JsonSerializer.SerializeToUtf8Bytes(artifacts));
return exit;
