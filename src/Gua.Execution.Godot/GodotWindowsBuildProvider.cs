using System.Security.Cryptography;

namespace Gua.Execution.Godot;

/// <summary>Exports a Windows Desktop preset from a pinned Godot project.</summary>
public sealed record GodotWindowsBuildProvider(string Executable, string Preset, string ProductRoot,
    string ProjectDirectory = ".") : IBuildProvider
{
    public async Task<Product> BuildAsync(string sourceDirectory, string commitSha, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows Desktop export requires a Windows host.");
        if (!Path.IsPathFullyQualified(Executable) || !File.Exists(Executable))
            throw new ArgumentException("Expected an installed Godot executable.", nameof(Executable));
        if (string.IsNullOrWhiteSpace(Preset)) throw new ArgumentException("Expected an export preset.", nameof(Preset));
        if (!Path.IsPathFullyQualified(ProductRoot)) throw new ArgumentException("Expected an absolute product root.", nameof(ProductRoot));
        var project = Product.Resolve(sourceDirectory, ProjectDirectory);
        Product.Resolve(project, "project.godot");

        var root = Path.GetFullPath(ProductRoot);
        if (Product.IsWithin(sourceDirectory, root))
            throw new ArgumentException("Exported products must live outside the checkout.", nameof(ProductRoot));
        var name = "godot-" + Guid.NewGuid().ToString("N");
        var stage = Directory.CreateDirectory(Path.Combine(root, name + ".partial")).FullName;
        try
        {
            var output = Path.Combine(stage, "game.exe");
            await ToolProcess.RunAsync(Executable, ["--headless", "--path", project, "--export-release", Preset, output], token, project);
            Product.Resolve(stage, "game.exe");
            string digest;
            await using (var stream = File.OpenRead(output))
            {
                if (stream.Length == 0) throw new InvalidDataException("Godot exported an empty game.exe.");
                digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, Path.Combine(root, name));
            return new Product(name, Path.Combine(name, "game.exe"), digest, commitSha);
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
        }
    }
}
