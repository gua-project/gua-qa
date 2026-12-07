using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Gua.QA.Cli;

internal static class LocalUiProject
{
    internal static async Task<Settings> BuildAsync(string path, CancellationToken token)
    {
        string project = Path.GetFullPath(path);
        if (Directory.Exists(project))
        {
            var candidates = Directory.EnumerateFiles(project, "*.csproj").Take(2).ToArray();
            if (candidates.Length != 1)
                throw new InvalidDataException("Specify a .csproj file or a directory containing exactly one .csproj file.");
            project = candidates[0];
        }
        if (!File.Exists(project) || !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"UI test project not found: {project}");

        string metadata = Path.GetTempFileName();
        try
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(project)!,
                ArgumentList = { "build", project, "-c", "Release", "-target:Build", "-getProperty:TargetPath,NetCoreRoot",
                    "-getResultOutputFile:" + metadata }
            };
            using var build = Process.Start(start) ?? throw new IOException("Could not start the .NET SDK.");
            try { await build.WaitForExitAsync(token); }
            catch (OperationCanceledException)
            {
                try { build.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (build.HasExited) { }
                await build.WaitForExitAsync();
                throw;
            }
            if (build.ExitCode != 0) throw new IOException($"UI test project build failed (exit {build.ExitCode}).");

            using var properties = JsonDocument.Parse(await File.ReadAllTextAsync(metadata, token));
            var values = properties.RootElement.GetProperty("Properties");
            string assembly = values.GetProperty("TargetPath").GetString()!;
            if (!Path.IsPathFullyQualified(assembly) || !File.Exists(assembly))
                throw new InvalidDataException("Expected a single target framework producing a UI test DLL.");
            var host = new FileInfo(Path.Combine(values.GetProperty("NetCoreRoot").GetString()!,
                OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
            host = (FileInfo?)host.ResolveLinkTarget(true) ?? host;
            using var input = host.OpenRead();
            string digest = Convert.ToHexString(await SHA256.HashDataAsync(input, token));
            var profile = new Profile(new Existing(host.Name, host.Name, digest), new("ui", Assembly: assembly),
                Guid.NewGuid(), GameArguments: ["--list-sdks"]);
            var settings = new Settings(1, host.DirectoryName!, Path.GetFullPath("artifacts/gua-qa"),
                new() { ["desktop"] = profile });
            profile.Validate(settings);
            return settings;
        }
        finally { File.Delete(metadata); }
    }
}
