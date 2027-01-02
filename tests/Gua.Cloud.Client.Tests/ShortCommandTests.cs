using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Execution;
using Gua.QA.Cli;
using Gua.Reporting;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed class ShortCommandTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("gua-quick-");
    private string Config => Path.Combine(root.FullName, "custom.json");
    private string Game => Path.Combine(root.FullName, "my game.exe");
    private Settings Settings => Gua.QA.Cli.Settings.Read(Config);
    private static readonly CliPrompts Batch = new(null, TextWriter.Null);
    private static CliPrompts Terminal(string input) => new(new StringReader(input), TextWriter.Null);
    private Task<int> Profile(string command, string[] args, CliPrompts? prompts = null) =>
        ProfileCommand.ExecuteAsync(command, [.. args, "--config", Config], default, prompts ?? Batch);

    public ShortCommandTests() => File.WriteAllText(Game, "fixture");
    public void Dispose() => root.Delete(true);

    [Fact]
    public void ProfileNamesAreNeverGuessedFromFilesOnDisk()
    {
        Assert.Equal(Path.GetFullPath("gua-qa.json"), RunOptions.Parse([]).Config);
        Assert.Equal("desktop", RunOptions.Parse(["desktop"]).Profile);
        Assert.Equal("tests", RunOptions.Parse(["tests"]).Profile);
        Assert.Equal("./tests", RunOptions.Parse(["./tests"]).UiProject);
        Assert.Equal("tests", RunOptions.Parse(["--ui-project", "tests"]).UiProject);
        Assert.Equal("Example.csproj", RunOptions.Parse(["Example.csproj"]).UiProject);
        Assert.Equal(RunOptions.Parse(["--config", Config, "--profile", "desktop"]),
            RunOptions.Parse(["desktop", "--config", Config]));
        Assert.Throws<InvalidDataException>(() => RunOptions.Parse(["a", "--profile", "b"]));
        Assert.Throws<InvalidDataException>(() => RunOptions.Parse(["--config", Config, "./tests"]));
        Assert.Throws<InvalidDataException>(() => RunOptions.Parse(["--ui-project", "tests", "--profile", "a"]));
        Assert.Throws<InvalidDataException>(() => RunOptions.Parse(["--profile"]));
        Assert.Throws<InvalidDataException>(() => RunOptions.Parse(["--bad"]));
    }

    [Fact]
    public async Task SelectionIsExplicitThenDefaultThenSoleOtherwiseRequiresATerminal()
    {
        Assert.Equal(0, await Profile("init", [Game]));
        Assert.Equal("smoke", await Batch.SelectProfileAsync(Settings, null, default));
        Assert.Equal(0, await Profile("add", ["desktop", "visual", "--adapter", Game]));
        await Assert.ThrowsAsync<InvalidDataException>(() => Batch.SelectProfileAsync(Settings, null, default));
        Assert.Equal("desktop", await Terminal("99\n2\n").SelectProfileAsync(Settings, null, default));
        Assert.Null(Settings.DefaultProfile);
        Assert.Equal(2, await Profile("default", ["unknown"]));
        Assert.Equal(2, await Profile("default", ["desktop", "--clear"]));
        Assert.Equal(0, await Profile("default", ["desktop"]));
        Assert.Equal("desktop", await Batch.SelectProfileAsync(Settings, null, default));
        Assert.Equal("smoke", await Batch.SelectProfileAsync(Settings, "smoke", default));
        Assert.Equal(0, await Profile("add", ["next", "process"]));
        Assert.Equal(0, await CloudEnable.ExecuteAsync(["desktop", "--project", "test", "--runner-id", "qa",
            "--config", Config], default));
        Assert.Equal("cloud", Settings.Profiles["desktop"].Output);
        Assert.Equal("local", Settings.Profiles["next"].Output);
        Assert.Equal("desktop", Settings.DefaultProfile);
        Assert.Equal(0, await Profile("default", ["--clear"]));
        Assert.Null(Settings.DefaultProfile);
        var invalid = JsonNode.Parse(File.ReadAllText(Config))!;
        invalid["defaultProfile"] = "unknown";
        File.WriteAllText(Config, invalid.ToJsonString());
        Assert.Throws<InvalidDataException>(() => Settings);
    }

    [Fact]
    public async Task WizardSupportsSingleImagesAndPromptCancellation()
    {
        Assert.Equal(2, await Profile("init", []));
        Assert.Equal(4, await Profile("init", [], Terminal($"{Game}\n")));
        Assert.False(File.Exists(Config));
        var input = Terminal($"\"{Game}\"\nvisual\n{Game}\ntitle\nwindows-gl\n640\n360\n\n");
        Assert.Equal(0, await Profile("init", [], input));
        var test = Settings.Profiles["desktop"].Test;
        Assert.Equal(new VisualBaseline("title", "windows-gl", 640, 360), test.Baseline);
        Assert.Equal(Game, test.Executable);
    }

    [Fact]
    public async Task InteractiveAddCanSelectASourceAndConfigureAVisualBaseline()
    {
        Assert.Equal(0, await Profile("init", [Game]));
        Assert.Equal(0, await Profile("add", ["another", "process"]));
        var input = Terminal($"smoke\n{Game}\nmenu\nlinux\n800\n600\n");
        Assert.Equal(0, await Profile("add", ["desktop", "visual"], input));
        Assert.Equal(new VisualBaseline("menu", "linux", 800, 600), Settings.Profiles["desktop"].Test.Baseline);
    }

    [Fact]
    public async Task WizardCanConfigureAMultiScreenScenarioAndNameIt()
    {
        var input = Terminal($"{Game}\n3\n{Game}\ntitle, settings-open\nlinux\n800\n600\nmenu\n");
        Assert.Equal(0, await Profile("init", [], input));
        Assert.Equal(new[] { "title", "settings-open" },
            Settings.Profiles["menu"].Test.Scenario!.Checkpoints.Select(p => p.Id));
    }

    [Fact]
    public async Task RefreshRequiresReviewAndOnlyUpdatesTheSelectedProfile()
    {
        Assert.Equal(0, await Profile("init", [Game, "--game-arg", "--debug"]));
        Assert.Equal(0, await Profile("add", ["second", "process"]));
        Assert.Equal(0, await Profile("default", ["second"]));
        var original = File.ReadAllBytes(Config);
        File.WriteAllText(Game, "replacement");
        var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Game)));
        Assert.Equal(2, await Profile("refresh", []));
        Assert.Equal(2, await Profile("refresh", ["--reviewed-sha256", new string('0', 64)]));
        Assert.Equal(4, await Profile("refresh", [], Terminal("\n")));
        Assert.Equal(original, File.ReadAllBytes(Config));
        Assert.Equal(0, await Profile("refresh", [], Terminal("y\n")));
        Assert.Equal("second", Settings.DefaultProfile);
        var second = Settings.Profiles["second"];
        Assert.Equal(digest, Assert.IsType<Existing>(second.Source).Sha256.ToLowerInvariant());
        Assert.NotEqual(Settings.Profiles["smoke"].Source, second.Source);
        Assert.Equal(new[] { "--debug" }, second.GameArguments);
        Assert.Equal(0, await Profile("refresh", ["smoke", "--reviewed-sha256", digest]));
        Assert.Equal(second.Source, Settings.Profiles["smoke"].Source);
        Assert.Equal(0, await Profile("refresh", []));
    }

    [Fact]
    public async Task RefreshRechecksTheExecutableAfterConfirmation()
    {
        Assert.Equal(0, await Profile("init", [Game]));
        var original = File.ReadAllBytes(Config);
        File.WriteAllText(Game, "replacement");
        var prompts = new CliPrompts(new ChangedDuringPrompt(Game), TextWriter.Null);
        Assert.Equal(2, await Profile("refresh", [], prompts));
        Assert.Equal(original, File.ReadAllBytes(Config));
    }

    private sealed class ChangedDuringPrompt(string path) : TextReader
    {
        public override string ReadLine()
        {
            File.WriteAllText(path, "changed again");
            return "yes";
        }
    }

    [Fact]
    public async Task RefreshRejectsOtherProvidersAndFilesOutsideTheProduct()
    {
        Assert.Equal(0, await Profile("init", [Game]));
        var doc = ConfigEdit.Read(Config).Document;
        var smoke = doc["profiles"]!["smoke"]!;
        smoke["source"]!["productPath"] = "subdir";
        root.CreateSubdirectory("subdir");
        File.WriteAllText(Config, doc.ToJsonString());
        Assert.Equal(2, await Profile("refresh", [], Terminal("y\n")));
        smoke["source"] = JsonSerializer.SerializeToNode<Source>(
            new Artifact(new Uri("https://example.org/game.zip"), new string('0', 64), "game"), Settings.Json);
        File.WriteAllText(Config, doc.ToJsonString());
        var original = File.ReadAllBytes(Config);
        Assert.Equal(2, await Profile("refresh", [], Terminal("y\n")));
        Assert.Equal(original, File.ReadAllBytes(Config));
    }

    [Fact]
    public async Task StatusChecksRegistrationWithoutUsingRuntimeCredentials()
    {
        Assert.Equal(0, await Profile("init", [Game, "--type", "visual", "--adapter", Game]));
        var doc = ConfigEdit.Read(Config).Document;
        var smoke = doc["profiles"]!["smoke"]!;
        smoke.AsObject().Remove("deviceId");
        smoke["ios"] = new JsonObject { ["name"] = "tablet", ["bundleId"] = "example.game" };
        File.WriteAllText(Config, doc.ToJsonString());
        var settings = Settings;
        var output = new StringWriter();
        await StatusCommand.WriteAsync(settings, false, output, default);
        Assert.Contains("Missing or invalid registration", output.ToString());
        var registry = Directory.CreateDirectory(Path.Combine(settings.StateDirectory, "registered-devices"));
        var device = new RuntimeDevice(Guid.NewGuid(), "ws://127.0.0.1:12345", true, "fixture", "test-only");
        File.WriteAllText(Path.Combine(registry.FullName, "tablet.json"), JsonSerializer.Serialize(device));
        output = new StringWriter();
        await StatusCommand.WriteAsync(settings, false, output, default);
        Assert.Contains("Registered (connection not checked)", output.ToString());
        Assert.DoesNotContain("test-only", output.ToString());
        Assert.DoesNotContain("127.0.0.1", output.ToString());
    }

    [Fact]
    public async Task StatusUsesFinishTimeAndReportsLocalProblemsWithoutLaunching()
    {
        Assert.Equal(0, await Profile("init", [Game]));
        var settings = Settings;
        async Task<string> Status()
        {
            var output = new StringWriter();
            await StatusCommand.WriteAsync(settings, false, output, default);
            return output.ToString();
        }
        Assert.Contains("Ready", await Status());
        Assert.False(Directory.Exists(settings.StateDirectory));
        var runs = Path.Combine(settings.StateDirectory, "runs");
        var device = settings.Profiles["smoke"].DeviceId!.Value;
        var env = new ReportEnvironment("smoke", device, "fixture", new string('0', 64));
        var now = DateTimeOffset.UtcNow;
        await new LocalReport(runs, "newer").SaveAsync(new("newer", "process", env, null, now, now, "passed", 0, []));
        await new LocalReport(runs, "older").SaveAsync(new("older", "process", env, null, now.AddSeconds(-2), now.AddSeconds(-1), "failed", 1, []));
        var incomplete = new LocalReport(runs, "incomplete");
        File.WriteAllText(Path.Combine(incomplete.DirectoryPath, "envelope.json"), "{");
        File.WriteAllText(Game, "new");
        using var reservation = DeviceReservation.Acquire(Path.Combine(settings.StateDirectory, "devices"), device);
        string status = await Status();
        Assert.Contains("* smoke", status);
        Assert.Contains("Build changed", status);
        Assert.Contains("Device reserved", status);
        var lastRun = Assert.Single(status.Split(Environment.NewLine), line =>
            line.StartsWith("Last run", StringComparison.Ordinal));
        Assert.EndsWith(" newer", lastRun);
        Assert.Contains(" passed ", lastRun);
    }
}
