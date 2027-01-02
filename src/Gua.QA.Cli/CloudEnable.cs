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
            var options = CliOptions.Parse(args, ["--profile"], ["--profile", "--ui-project", "--origin", "--project", "--runner-id"]);
            string? uiProject = options.Take("--ui-project");
            string? profile = options.Take("--profile");
            if ((uiProject == null) == (profile == null))
                throw new InvalidDataException("Specify either --ui-project or --profile.");
            string path = options.ConfigPath();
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
                document = ConfigEdit.Read(path).Document;
            }

            if (document["profiles"]?[profile!] is not JsonObject target ||
                (string?)target["test"]?["type"] is not ("ui" or "visual"))
                throw new InvalidDataException("Expected an existing UI or Visual profile.");

            var cloud = document["cloud"] as JsonObject ?? new JsonObject();
            foreach (var (option, key) in new[] { ("--origin", "origin"), ("--project", "project"), ("--runner-id", "runnerId") })
                if (options.Take(option) is { } value) cloud[key] = value;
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
