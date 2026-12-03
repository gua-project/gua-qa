using System.Diagnostics;
using Gua.Execution.Unity;
using Xunit;

namespace Gua.Execution.Tests;

public sealed class UnityBuildTests
{
    private sealed class UnityInstalledFactAttribute : FactAttribute
    {
        public UnityInstalledFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GUA_TEST_UNITY")))
                Skip = "Set GUA_TEST_UNITY to a licensed Windows Unity Editor with Windows build support.";
        }
    }

    [UnityInstalledFact]
    public async Task ExportsWindowsPlayerWithGameData()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var source = root.CreateSubdirectory("unity fixture");
            var settings = source.CreateSubdirectory("ProjectSettings");
            var assets = source.CreateSubdirectory("Assets");
            source.CreateSubdirectory("Packages");
            File.WriteAllText(Path.Combine(source.FullName, "Packages", "manifest.json"), """{"dependencies":{}}""");
            File.WriteAllText(Path.Combine(settings.FullName, "ProjectVersion.txt"), "m_EditorVersion: 6000.5.3f1");
            const string sceneGuid = "e3937254fa414f2599ead92c23ae66cd";
            File.WriteAllText(Path.Combine(assets.FullName, "Empty.unity"), """
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1660057539 &9223372036854775807
                SceneRoots:
                  m_Roots: []
                """);
            File.WriteAllText(Path.Combine(assets.FullName, "Empty.unity.meta"), $"fileFormatVersion: 2\nguid: {sceneGuid}\n");
            File.WriteAllText(Path.Combine(settings.FullName, "EditorBuildSettings.asset"), $$"""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1045 &1
                EditorBuildSettings:
                  m_ObjectHideFlags: 0
                  serializedVersion: 2
                  m_Scenes:
                  - enabled: 1
                    path: Assets/Empty.unity
                    guid: {{sceneGuid}}
                  m_configObjects: {}
                """);
            var products = Path.Combine(root.FullName, "products");
            var provider = new UnityBuildProvider(Environment.GetEnvironmentVariable("GUA_TEST_UNITY")!,
                UnityPlayerTarget.Windows64, products);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            async Task<string> Git(params string[] arguments)
            {
                var start = new ProcessStartInfo("git") { WorkingDirectory = source.FullName, RedirectStandardOutput = true };
                foreach (var argument in arguments) start.ArgumentList.Add(argument);
                using var child = Process.Start(start)!;
                string output = await child.StandardOutput.ReadToEndAsync(timeout.Token);
                await child.WaitForExitAsync(timeout.Token);
                Assert.Equal(0, child.ExitCode);
                return output.Trim();
            }
            await Git("init", "-b", "main");
            await Git("add", ".");
            await Git("-c", "user.name=fixture", "-c", "user.email=fixture@localhost", "commit", "-m", "fixture");
            var scratch = Path.Combine(root.FullName, "scratch");
            var sourceBuild = new GitBuild(source.FullName, "refs/heads/main", await Git("rev-parse", "HEAD"), scratch, provider);
            var product = await sourceBuild.AcquireAsync(timeout.Token);
            Assert.Empty(Directory.GetFileSystemEntries(scratch));
            var verified = await product.VerifyAsync(products, timeout.Token);
            Assert.Equal("Game.exe", Path.GetFileName(verified.EntryPoint));
            Assert.True(File.Exists(Path.Combine(verified.Path, "Game_Data", "level0")));
        }
        finally
        {
            foreach (var file in root.EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
            root.Delete(true);
        }
    }
}
