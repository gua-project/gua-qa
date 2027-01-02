using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Execution;
using static Gua.QA.Cli.CliPrompts;

namespace Gua.QA.Cli;

internal static class ProfileCommand
{
    internal const string Usage = """
        gua-qa init [<game> | --game <file>] [--name <id>] [--type <type>] [--device-id <guid>] [--game-arg <value>]...
        gua-qa profile add (<id> <type> | --name <id> --type <type>) [--from <profile>]
        gua-qa profile default <id> | --clear
        gua-qa profile refresh [<id>] [--reviewed-sha256 <new-digest>]
        All commands accept --config <file> (default gua-qa.json).
        Run init without arguments in a terminal for guided setup. With a game path the defaults are smoke and process.
        Test types: process, ui (--assembly <dll> or --adapter <file>), visual or playtest (--adapter <file>).
        Repeat --adapter-arg <value> for adapter arguments.
        Visual: (--baseline <name> | --checkpoints <id,id,...>) --environment <id> --width <px> --height <px>
        """;

    internal static async Task<int> ExecuteAsync(string command, string[] args, CancellationToken token, CliPrompts? prompts = null)
    {
        if (args is ["--help" or "-h"]) { Console.WriteLine(Usage); return 0; }
        prompts ??= ConsoleSession();
        try
        {
            if (command is "default" or "refresh")
                return await UpdateAsync(command, args, prompts, token);
            bool init = command == "init";
            string[] shared = ["--name", "--type", "--assembly", "--adapter", "--adapter-arg",
                "--baseline", "--checkpoints", "--environment", "--width", "--height"];
            var options = init
                ? CliOptions.Parse(args, ["--game"], [.. shared, "--game", "--device-id", "--game-arg"])
                : CliOptions.Parse(args, ["--name", "--type"], [.. shared, "--from"]);
            string path = options.ConfigPath();
            bool wizard = init && prompts.Interactive && !options.Has("--game") && !options.Has("--type");
            string? name = options.Take("--name"), type = options.Take("--type");
            if (!init && (name == null || type == null)) throw new InvalidDataException(Usage);
            if (name != null) Settings.CheckId(name);

            using var editLock = ConfigEdit.Lock(path);
            JsonObject document;
            Profile profile;
            if (init)
            {
                if (File.Exists(path)) throw new InvalidDataException("Config already exists. Use profile add.");
                string game = await InputFile("--game", options.Take("--game"), prompts, token);
                if (wizard)
                {
                    string[] types = ["process", "ui", "visual", "playtest"];
                    type = types[await prompts.ChooseAsync(Text("テストの種類", "Test type"), types, token, 0)];
                }
                type ??= "process";
                Guid device = options.Take("--device-id") is not { } id ? Guid.NewGuid()
                    : Guid.TryParse(id, out var parsed) ? parsed : throw new InvalidDataException("Invalid --device-id.");
                string entry = Path.GetFileName(game);
                string root = Path.GetDirectoryName(game)!;
                var inspected = await Product.InspectAsync(root, entry, entry, token);
                profile = new(new Existing(entry, entry, inspected.Sha256), new(type), device,
                    GameArguments: options.GameArgs.Count == 0 ? null : options.GameArgs.ToArray());
                document = new JsonObject
                {
                    ["schemaVersion"] = 1, ["productRoot"] = root,
                    ["stateDirectory"] = Path.Combine(Path.GetDirectoryName(path)!, "artifacts", "gua-qa"),
                    ["profiles"] = new JsonObject()
                };
            }
            else
            {
                var (settings, current) = ConfigEdit.Read(path);
                if (settings.Profiles.ContainsKey(name!)) throw new InvalidDataException("Profile already exists.");
                string from = await prompts.SelectProfileAsync(settings, options.Take("--from"), token, source: true);
                var source = settings.Profiles[from];
                profile = new(source.Source, new(type!), source.DeviceId, GameArguments: source.GameArguments, Ios: source.Ios);
                document = current;
            }

            bool guideTest = wizard || prompts.Interactive && !options.Has("--adapter") && !options.Has("--assembly");
            profile = profile with { Test = await CreateTestAsync(type!, options, guideTest, prompts, token) };
            if (name == null)
            {
                string fallback = wizard && type != "process" ? "desktop" : "smoke";
                var reply = wizard ? await prompts.AskAsync(Text("プロファイル名", "Profile name") + $" [{fallback}]:", token) : "";
                name = reply.Length == 0 ? fallback : reply;
                Settings.CheckId(name);
            }
            if (!init && !JsonNode.DeepEquals(document, ConfigEdit.Read(path).Document))
                throw new InvalidDataException("Configuration changed during profile setup.");
            document["profiles"]![name] = JsonSerializer.SerializeToNode(profile, ConfigEdit.OutputJson);
            await ConfigEdit.SaveAsync(document, path, !init, token);
            Console.WriteLine($"Created local profile {name} ({path}).");
            if (wizard) Console.WriteLine($"SHA-256: {((Existing)profile.Source).Sha256}\nDevice: {profile.DeviceId}");
            return 0;
        }
        catch (OperationCanceledException) { return 4; }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine(e.Message); return 2;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.Error.WriteLine(e.Message); return 3;
        }
    }

    private static async Task<TestSpec> CreateTestAsync(string type, CliOptions options, bool wizard, CliPrompts prompts, CancellationToken token)
    {
        if (type is not ("process" or "ui" or "visual" or "playtest")) throw new InvalidDataException(Usage);
        if (type == "process")
        {
            options.EnsureEmpty();
            if (options.AdapterArgs.Count != 0) throw new InvalidDataException(Usage);
            return new(type);
        }

        bool assembly = type == "ui" && !options.Has("--adapter");
        if (wizard && assembly && !options.Has("--assembly"))
            assembly = await prompts.ChooseAsync(Text("UI テスト", "UI test"), ["Test DLL", "Adapter"], token, 0) == 0;
        if (assembly && options.AdapterArgs.Count != 0) throw new InvalidDataException(Usage);
        string option = assembly ? "--assembly" : "--adapter";
        string file = await InputFile(option, options.Take(option), prompts, token);
        VisualBaseline? baseline = null;
        VisualScenario? scenario = null;
        if (type == "visual")
        {
            string? single = options.Take("--baseline"), multiple = options.Take("--checkpoints");
            if (wizard && single == null && multiple == null)
            {
                var ids = await prompts.AskAsync(Text("基準画像名（複数画面は ID をカンマ区切りで指定、空欄でアダプターに任せる）:",
                    "Baseline name (comma-separated IDs for a scenario, Enter for adapter-managed):"), token);
                if (ids.Contains(',')) multiple = ids;
                else if (ids.Length > 0) single = ids;
            }
            if (single != null && multiple != null) throw new InvalidDataException("Choose --baseline or --checkpoints.");
            if (single != null || multiple != null)
            {
                async Task<string> Field(string key) => wizard && !options.Has(key)
                    ? await prompts.AskAsync($"{key}:", token) : options.Require(key);
                string environment = await Field("--environment");
                if (!int.TryParse(await Field("--width"), out int width) || !int.TryParse(await Field("--height"), out int height))
                    throw new InvalidDataException("Invalid dimensions.");
                if (single != null) baseline = new(single, environment, width, height);
                else scenario = new(environment, width, height, multiple!.Split(',', StringSplitOptions.TrimEntries)
                    .Select(value => new CheckpointSpec(value)).ToArray());
            }
        }
        options.EnsureEmpty();
        if (assembly) return new(type, Assembly: file);
        return new(type, file, options.AdapterArgs.ToArray(), Baseline: baseline, Scenario: scenario);
    }

    private static async Task<string> InputFile(string option, string? value, CliPrompts prompts, CancellationToken token)
    {
        if (value == null && prompts.Interactive)
        {
            string label = option switch
            {
                "--game" => Text("ゲームの実行ファイル", "Game executable"),
                "--assembly" => Text("UI テスト DLL", "UI test DLL"),
                _ => Text("アダプターの実行ファイル", "Adapter executable")
            };
            value = (await prompts.AskAsync(label + ":", token)).Trim('"');
        }
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException($"Specify {option}.");
        string path = Path.GetFullPath(value);
        if (!File.Exists(path)) throw new InvalidDataException($"File for {option} not found: {path}");
        return path;
    }

    private static async Task<int> UpdateAsync(string command, string[] args, CliPrompts prompts, CancellationToken token)
    {
        bool refresh = command == "refresh";
        var options = refresh
            ? CliOptions.Parse(args, ["--profile"], ["--profile", "--reviewed-sha256"])
            : CliOptions.Parse(args, ["--profile"], ["--profile"], ["--clear"]);
        string path = options.ConfigPath();
        string? requested = options.Take("--profile");
        using var editLock = ConfigEdit.Lock(path);
        var (settings, document) = ConfigEdit.Read(path);
        if (!refresh)
        {
            bool clear = options.Has("--clear");
            if (clear == (requested != null)) throw new InvalidDataException("Specify a profile or --clear.");
            if (clear) document.Remove("defaultProfile");
            else document["defaultProfile"] = await prompts.SelectProfileAsync(settings, requested, token);
            await ConfigEdit.SaveAsync(document, path, true, token);
            Console.WriteLine(clear ? "Cleared default profile." : $"Default profile: {requested}");
            return 0;
        }

        string name = await prompts.SelectProfileAsync(settings, requested, token);
        if (settings.Profiles[name].Source is not Existing source)
            throw new InvalidDataException("Refresh requires an existing product. Git commits and CI archives are pinned separately.");
        var product = source.ToProduct();
        var inspected = await Product.InspectAsync(settings.ProductRoot, source.ProductPath, source.EntryPoint, token);
        Console.WriteLine($"{name}  {inspected.EntryPoint}\nOld SHA-256: {source.Sha256}\nNew SHA-256: {inspected.Sha256}");
        if (options.Take("--reviewed-sha256") is { } reviewed)
        {
            if (!inspected.Sha256.Equals(reviewed, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Reviewed SHA-256 does not match the current executable.");
        }
        else if (!source.Sha256.Equals(inspected.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            if (!prompts.Interactive) throw new InvalidDataException("Review the new build and specify --reviewed-sha256 <digest>.");
            var reply = await prompts.AskAsync(Text("このプロファイルの SHA-256 を更新しますか？ [y/N]",
                "Update this profile's SHA-256? [y/N]"), token);
            if (!reply.Equals("y", StringComparison.OrdinalIgnoreCase) && !reply.Equals("yes", StringComparison.OrdinalIgnoreCase))
                return 4;
        }
        if (source.Sha256.Equals(inspected.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("Already up to date.");
            return 0;
        }
        await (product with { Sha256 = inspected.Sha256 }).VerifyAsync(settings.ProductRoot, token);
        if (!JsonNode.DeepEquals(document, ConfigEdit.Read(path).Document))
            throw new InvalidDataException("Configuration changed during review.");
        document["profiles"]![name]!["source"]!["sha256"] = inspected.Sha256;
        await ConfigEdit.SaveAsync(document, path, true, token);
        Console.WriteLine($"Updated {name}.");
        if (source.CommitSha != null)
            Console.WriteLine($"Check that the configured commitSha still describes this build: {source.CommitSha}");
        return 0;
    }
}
