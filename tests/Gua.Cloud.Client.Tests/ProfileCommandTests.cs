using System.Security.Cryptography;
using Gua.QA.Cli;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed class ProfileCommandTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private string Config => Path.Combine(root.FullName, "custom.json");
    private string Game => Path.Combine(root.FullName, "my game.exe");

    public ProfileCommandTests() => File.WriteAllText(Game, "fixture");
    public void Dispose() => root.Delete(true);

    private Task<int> Execute(bool init, params string[] args) =>
        ProfileCommand.ExecuteAsync(init ? "init" : "add", ["--config", Config, .. args], CancellationToken.None,
            new CliPrompts(null, TextWriter.Null));

    [Fact]
    public async Task InitAndAddPreservePinnedSourceAndDevice()
    {
        Assert.Equal(0, await Execute(true, "--game", Game, "--game-arg", "--debug"));
        var settings = Settings.Read(Config);
        var smoke = settings.Profiles["smoke"];
        Assert.Equal("process", smoke.Test.Type);
        Assert.Equal(root.FullName, settings.ProductRoot);
        Assert.NotNull(smoke.DeviceId);
        Assert.Equal(new Existing(Path.GetFileName(Game), Path.GetFileName(Game),
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Game)))), smoke.Source);
        File.WriteAllText(Game, "changed");
        Assert.Equal(0, await Execute(false, "--name", "desktop", "--type", "visual", "--adapter", Game,
            "--adapter-arg", "test.dll", "--adapter-arg", "123", "--environment", "desktop",
            "--width", "640", "--height", "360", "--checkpoints", "title, settings"));
        var desktop = Settings.Read(Config).Profiles["desktop"];
        Assert.Equal(smoke.DeviceId, desktop.DeviceId);
        Assert.Equal(smoke.Source, desktop.Source);
        Assert.Equal(new[] { "--debug" }, desktop.GameArguments);
        Assert.Equal(new[] { "test.dll", "123" }, desktop.Test.Arguments);
        Assert.Equal(new[] { "title", "settings" }, desktop.Test.Scenario!.Checkpoints.Select(p => p.Id));
        Assert.Equal(2, await Execute(false, "--name", "third", "--type", "process"));
        Assert.Equal(0, await Execute(false, "--name", "third", "--type", "process", "--from", "desktop"));
    }

    [Fact]
    public async Task UiAssemblyAndCloudProfileArePreservedWhenAddingLocalAdapter()
    {
        string assembly = Path.ChangeExtension(Game, ".dll");
        File.Copy(Game, assembly);
        var device = Guid.NewGuid();
        Assert.Equal(0, await Execute(true, "--game", Game, "--device-id", device.ToString(),
            "--name", "suite", "--type", "ui", "--assembly", assembly));
        Assert.Equal(0, await CloudEnable.ExecuteAsync(["--config", Config, "--profile", "suite",
            "--project", "demo", "--runner-id", "host"], CancellationToken.None));
        Assert.Equal(0, await Execute(false, "--name", "play", "--type", "playtest", "--adapter", Game));
        var saved = Settings.Read(Config);
        Assert.Equal("cloud", saved.Profiles["suite"].Output);
        Assert.Equal(assembly, saved.Profiles["suite"].Test.Assembly);
        Assert.Equal("local", saved.Profiles["play"].Output);
        Assert.Equal(device, saved.Profiles["play"].DeviceId);
        Assert.Equal(Game, saved.Profiles["play"].Test.Executable);
    }

    [Fact]
    public async Task ErrorsLeaveConfigUntouched()
    {
        Assert.Equal(2, await Execute(true, "--game", Game + ".missing"));
        Assert.Equal(2, await Execute(true, "--game", Game, "--game", Game));
        Assert.Equal(2, await Execute(true, "--game", Game, "--adapter", Game));
        Assert.False(File.Exists(Config));
        Assert.Equal(0, await Execute(true, "--game", Game));
        var original = File.ReadAllBytes(Config);
        Assert.Equal(2, await Execute(true, "--game", Game));
        Assert.Equal(2, await Execute(false, "--name", "smoke", "--type", "process"));
        Assert.Equal(2, await Execute(false, "--name", "visual", "--type", "visual", "--adapter", Game,
            "--environment", "win", "--width", "10", "--height", "10", "--checkpoints", "a,A"));
        using (ConfigEdit.Lock(Config))
            Assert.Equal(3, await Execute(false, "--name", "locked", "--type", "process"));
        Assert.Equal(original, File.ReadAllBytes(Config));
        Assert.Equal(2, root.GetFiles().Length);
    }
}
