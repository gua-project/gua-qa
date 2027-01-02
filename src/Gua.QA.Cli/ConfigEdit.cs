using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Gua.QA.Cli;

internal static class ConfigEdit
{
    internal static readonly JsonSerializerOptions OutputJson = new(Settings.Json)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    internal static FileStream Lock(string path) => new(path + ".lock", FileMode.CreateNew,
        FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);

    internal static async Task<Settings> SaveAsync(JsonObject document, string path, bool overwrite, CancellationToken token)
    {
        string stage = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (file)
                await JsonSerializer.SerializeAsync(file, document, OutputJson, token);
            var saved = Settings.Read(stage);
            token.ThrowIfCancellationRequested();
            File.Move(stage, path, overwrite);
            return saved with { ConfigurationPath = path };
        }
        finally { File.Delete(stage); }
    }
}
