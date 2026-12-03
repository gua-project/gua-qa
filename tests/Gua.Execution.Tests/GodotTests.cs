using System.Diagnostics;
using Gua.Execution.Godot;
using Xunit;

namespace Gua.Execution.Tests;

public sealed class GodotTests
{
    private sealed class GodotInstalledFactAttribute : FactAttribute
    {
        public GodotInstalledFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GUA_TEST_GODOT")))
                Skip = "Set GUA_TEST_GODOT to the Windows Godot executable with matching export templates.";
        }
    }

    [Fact]
    public async Task RejectsUnsupportedHostOrProjectOutsideCheckout()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var source = root.CreateSubdirectory("checkout");
            var provider = new GodotWindowsBuildProvider(Environment.ProcessPath!, "Windows Desktop", root.FullName, "..");
            Task<Product> Build() => provider.BuildAsync(source.FullName, new string('a', 40), default);
            if (OperatingSystem.IsWindows()) await Assert.ThrowsAsync<InvalidDataException>(Build);
            else await Assert.ThrowsAsync<PlatformNotSupportedException>(Build);
        }
        finally { root.Delete(true); }
    }

    [GodotInstalledFact]
    public async Task ExportsLaunchesAndReusesWindowsProduct()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var source = root.CreateSubdirectory("source");
            var project = source.CreateSubdirectory("fixture project");
            File.WriteAllText(Path.Combine(project.FullName, "project.godot"), """
                config_version=5
                [application]
                config/name="QA fixture"
                run/main_scene="res://game.tscn"
                [rendering]
                renderer/rendering_method="gl_compatibility"
                """);
            File.WriteAllText(Path.Combine(project.FullName, "game.tscn"), """
                [gd_scene load_steps=2 format=3]
                [ext_resource type="Script" path="res://game.gd" id="1"]
                [node name="Game" type="Node"]
                script = ExtResource("1")
                """);
            File.WriteAllText(Path.Combine(project.FullName, "game.gd"), """
                extends Node
                func _ready():
                    var marker = OS.get_cmdline_user_args()[0]
                    var result = FileAccess.open(marker + ".tmp", FileAccess.WRITE)
                    result.store_string("ready")
                    result.close()
                    DirAccess.rename_absolute(marker + ".tmp", marker)
                """);
            const string preset = "QA Windows Desktop";
            File.WriteAllText(Path.Combine(project.FullName, "export_presets.cfg"), """
                [preset.0]
                name="QA Windows Desktop"
                platform="Windows Desktop"
                runnable=true
                export_filter="all_resources"
                include_filter=""
                exclude_filter=""
                [preset.0.options]
                binary_format/architecture="x86_64"
                binary_format/embed_pck=false
                application/modify_resources=false
                """);
            var products = root.CreateSubdirectory("exported products").FullName;
            var provider = new GodotWindowsBuildProvider(Environment.GetEnvironmentVariable("GUA_TEST_GODOT")!,
                preset, products, project.Name);
            var sha = new string('a', 40);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await Assert.ThrowsAsync<IOException>(() => (provider with { Preset = "missing" })
                .BuildAsync(source.FullName, sha, deadline.Token));
            Assert.Empty(Directory.GetFileSystemEntries(products));
            var product = await provider.BuildAsync(source.FullName, sha, deadline.Token);
            source.Delete(true);
            Assert.True(File.Exists(Path.Combine(products, product.ProductPath, "game.pck")));
            var host = new ExecutionHost(root.CreateSubdirectory("locks").FullName, products);
            for (int run = 0; run < 2; run++)
            {
                var marker = Path.Combine(root.FullName, $"ready {run}");
                var device = new LocalProcessDevice(Guid.NewGuid(), "--headless", "--", marker);
                using var process = await host.RunAsync(new ExistingProduct(product), device, new StartMode.Launch(),
                    async (context, ct) =>
                    {
                        Assert.Equal(sha, context.Product.CommitSha);
                        while (!File.Exists(marker)) await Task.Delay(50, ct);
                        return Process.GetProcessById(((ILocalProcessSession)context.Session).ProcessId);
                    }, TimeSpan.FromSeconds(20), deadline.Token);
                Assert.True(process.HasExited);
                Assert.Equal("ready", File.ReadAllText(marker));
            }
        }
        finally { root.Delete(true); }
    }
}
