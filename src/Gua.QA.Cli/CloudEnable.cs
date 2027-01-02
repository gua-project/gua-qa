using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gua.QA.Cli;

internal static class CloudEnable
{
    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken token)
    {
        try
        {
            var options = new Dictionary<string, string>();
            for (int i = 0; i < args.Length; i += 2)
            {
                if (args[i] is not ("--profile" or "--ui-project" or "--config" or "--origin" or "--project" or "--runner-id")
                    || i + 1 == args.Length || string.IsNullOrWhiteSpace(args[i + 1])
                    || args[i + 1].StartsWith("--") || !options.TryAdd(args[i], args[i + 1]))
                    throw new InvalidDataException("Invalid cloud enable options. See gua-qa --help.");
            }
            string? uiProject = options.GetValueOrDefault("--ui-project");
            string? profile = options.GetValueOrDefault("--profile");
            if ((uiProject == null) == (profile == null))
                throw new InvalidDataException("Specify either --ui-project or --profile.");
            string path = Path.GetFullPath(options.GetValueOrDefault("--config", "gua-qa.json"));
            using var editLock = ConfigEdit.Lock(path);
            JsonObject document;
            if (uiProject != null)
            {
                if (File.Exists(path))
                    throw new InvalidDataException("Config already exists. Use --profile to update it.");
                var local = await LocalUiProject.BuildAsync(uiProject, token);
                document = JsonSerializer.SerializeToNode(local, ConfigEdit.OutputJson)!.AsObject();
                profile = "desktop";
            }
            else
            {
                _ = Settings.Read(path);
                document = JsonNode.Parse(await File.ReadAllTextAsync(path, token))!.AsObject();
            }

            if (document["profiles"]?[profile!] is not JsonObject target ||
                (string?)target["test"]?["type"] is not ("ui" or "visual"))
                throw new InvalidDataException("Expected an existing UI or Visual profile.");

            var cloud = document["cloud"] as JsonObject ?? new JsonObject();
            foreach (var (option, key) in new[] { ("--origin", "origin"), ("--project", "project"), ("--runner-id", "runnerId") })
                if (options.TryGetValue(option, out var value)) cloud[key] = value;
            if (cloud["project"] == null || cloud["runnerId"] == null)
                throw new InvalidDataException("Specify --project and --runner-id for the initial Cloud configuration.");
            document["cloud"] = cloud;
            target["output"] = "cloud";

            var saved = await ConfigEdit.SaveAsync(document, path, uiProject == null, token);
            Console.WriteLine($"Cloud output enabled for {profile} at {saved.Cloud!.Origin} ({path}).");
            return 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return 4; }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine(e.Message); return 2;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or NotSupportedException)
        {
            Console.Error.WriteLine(e.Message); return 3;
        }
    }
}
