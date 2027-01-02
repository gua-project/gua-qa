using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gua.QA.Cli;

internal static class ProfileCommand
{
    internal const string Usage = """
        gua-qa init [--game <file>] [--name smoke] [--type process] [--device-id <guid>] [--game-arg <value>]...
        gua-qa profile add --name <id> --type <type> [--from <profile>]
        Both commands accept --config <file> (default gua-qa.json).
        Test types: process, ui (--assembly <dll> or --adapter <file>), visual or playtest (--adapter <file>).
        Repeat --adapter-arg <value> for adapter arguments.
        Visual scenario: --environment <id> --width <px> --height <px> --checkpoints <id,id,...>
        A terminal prompts for missing game, adapter or UI assembly paths.
        """;

    internal static async Task<int> ExecuteAsync(bool init, string[] args, CancellationToken token)
    {
        if (args is ["--help"] or ["-h"]) { Console.WriteLine(Usage); return 0; }
        try
        {
            var options = new Dictionary<string, string>();
            List<string> gameArgs = [], adapterArgs = [];
            for (int i = 0; i < args.Length; i += 2)
            {
                if (i + 1 == args.Length) throw new InvalidDataException(Usage);
                string key = args[i], value = args[i + 1];
                if (init && key == "--game-arg") gameArgs.Add(value);
                else if (key == "--adapter-arg") adapterArgs.Add(value);
                else if (!key.StartsWith("--") || value.StartsWith("--") || string.IsNullOrWhiteSpace(value)
                    || !options.TryAdd(key, value)) throw new InvalidDataException(Usage);
            }

            string path = Path.GetFullPath(Take("--config") ?? "gua-qa.json");
            string name = Take("--name") ?? (init ? "smoke" : throw new InvalidDataException(Usage));
            string type = Take("--type") ?? (init ? "process" : throw new InvalidDataException(Usage));
            Settings.CheckId(name);
            string? Take(string key) => options.Remove(key, out var value) ? value : null;

            using var editLock = ConfigEdit.Lock(path);
            JsonObject document;
            Profile profile;
            if (init)
            {
                if (File.Exists(path)) throw new InvalidDataException("Config already exists. Use profile add.");
                string game = InputFile("--game", Take("--game"));
                Guid device = Take("--device-id") is not { } id ? Guid.NewGuid()
                    : Guid.TryParse(id, out var parsed) ? parsed : throw new InvalidDataException("Invalid --device-id.");
                string entry = Path.GetFileName(game);
                string root = Path.GetDirectoryName(game)!;
                if ((File.GetAttributes(game) & FileAttributes.ReparsePoint) != 0 ||
                    (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked product path.");
                await using var stream = File.OpenRead(game);
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
                profile = new(new Existing(entry, entry, hash), new(type), device,
                    GameArguments: gameArgs.Count == 0 ? null : gameArgs.ToArray());
                document = new JsonObject
                {
                    ["schemaVersion"] = 1, ["productRoot"] = root,
                    ["stateDirectory"] = Path.Combine(Path.GetDirectoryName(path)!, "artifacts", "gua-qa"),
                    ["profiles"] = new JsonObject()
                };
            }
            else
            {
                var settings = Settings.Read(path);
                if (settings.Profiles.ContainsKey(name)) throw new InvalidDataException("Profile already exists.");
                string from = Take("--from") ?? (settings.Profiles.Count == 1 ? settings.Profiles.Keys.Single()
                    : throw new InvalidDataException("Specify --from to select the source profile."));
                if (!settings.Profiles.TryGetValue(from, out var source)) throw new InvalidDataException("Unknown --from profile.");
                profile = new(source.Source, new(type), source.DeviceId, GameArguments: source.GameArguments, Ios: source.Ios);
                document = JsonNode.Parse(await File.ReadAllTextAsync(path, token))!.AsObject();
            }

            profile = profile with { Test = CreateTest(type, options, adapterArgs) };
            document["profiles"]![name] = JsonSerializer.SerializeToNode(profile, ConfigEdit.OutputJson);
            await ConfigEdit.SaveAsync(document, path, !init, token);
            Console.WriteLine($"Created local profile {name} ({path}).");
            return 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return 4; }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine(e.Message); return 2;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.Error.WriteLine(e.Message); return 3;
        }
    }

    private static TestSpec CreateTest(string type, Dictionary<string, string> options, List<string> arguments)
    {
        string? Take(string key) => options.Remove(key, out var value) ? value : null;
        string Required(string key) => Take(key) ?? throw new InvalidDataException($"Specify {key}.");
        if (type is not ("process" or "ui" or "visual" or "playtest")) throw new InvalidDataException(Usage);

        VisualScenario? scenario = null;
        if (type == "visual" && Take("--checkpoints") is { } checkpoints)
        {
            var points = checkpoints.Split(',', StringSplitOptions.TrimEntries)
                .Select(value => new CheckpointSpec(value)).ToArray();
            if (!int.TryParse(Required("--width"), out int width) || !int.TryParse(Required("--height"), out int height))
                throw new InvalidDataException("Invalid dimensions.");
            scenario = new(Required("--environment"), width, height, points);
        }

        bool assembly = type == "ui" && !options.ContainsKey("--adapter");
        string option = assembly ? "--assembly" : "--adapter";
        string? file = type == "process" ? null : Take(option);
        if (options.Count != 0 || ((assembly || type == "process") && arguments.Count != 0))
            throw new InvalidDataException(Usage);
        if (type == "process") return new(type);
        if (assembly) return new(type, Assembly: InputFile(option, file));
        return new(type, InputFile(option, file), arguments.ToArray(), Scenario: scenario);
    }

    private static string InputFile(string option, string? value)
    {
        if (value == null && !Console.IsInputRedirected)
        {
            Console.Error.Write($"{option} path: ");
            value = Console.ReadLine()?.Trim().Trim('"');
        }
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException($"Specify {option}.");
        string path = Path.GetFullPath(value);
        if (!File.Exists(path)) throw new InvalidDataException($"File for {option} not found: {path}");
        return path;
    }
}
