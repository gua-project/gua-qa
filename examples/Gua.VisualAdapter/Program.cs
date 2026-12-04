using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Core;
using Gua.Testing.Visual;

// A game adapter can use its connected IGuaContext directly. This example accepts a captured PNG.
if (args.Length != 1) return 2;
static string Required(string name) => Environment.GetEnvironmentVariable(name) ??
    throw new InvalidOperationException("Missing " + name);
var output = Required("GUA_QA_OUTPUT");
var runId = Required("GUA_QA_RUN_ID");
var images = Path.Combine(output, "comparison");
byte[] actual = await File.ReadAllBytesAsync(args[0]);
using var context = new GuaContext();
context.SetScreenshot("data:image/png;base64," + Convert.ToBase64String(actual),
    BinaryPrimitives.ReadInt32BigEndian(actual.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(actual.AsSpan(20)));
int exit = 0;
try
{
    await GuaVisualAssertions.ExpectScreenshotAsync(context, Required("GUA_QA_BASELINE_NAME"), new()
    {
        BaselineDirectory = Required("GUA_QA_BASELINE_DIRECTORY"),
        BaselineVariant = Required("GUA_QA_BASELINE_VARIANT"),
        FailureDirectory = images
    });
}
catch (InvalidOperationException e)
{
    Console.Error.WriteLine(e.Message);
    exit = 1;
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
