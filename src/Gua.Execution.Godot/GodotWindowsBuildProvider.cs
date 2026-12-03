namespace Gua.Execution.Godot;

/// <summary>Exports a Windows Desktop preset from a pinned Godot project.</summary>
public sealed record GodotWindowsBuildProvider(string Executable, string Preset, string ProductRoot,
    string ProjectDirectory = ".") : IBuildProvider
{
    public Task<Product> BuildAsync(string sourceDirectory, string commitSha, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows Desktop export requires a Windows host.");
        if (!Path.IsPathFullyQualified(Executable) || !File.Exists(Executable))
            throw new ArgumentException("Expected an installed Godot executable.", nameof(Executable));
        if (string.IsNullOrWhiteSpace(Preset)) throw new ArgumentException("Expected an export preset.", nameof(Preset));
        if (!Path.IsPathFullyQualified(ProductRoot)) throw new ArgumentException("Expected an absolute product root.", nameof(ProductRoot));
        var project = Product.Resolve(sourceDirectory, ProjectDirectory);
        Product.Resolve(project, "project.godot");

        return ProductPublication.CreateAsync(ProductRoot, "game.exe", commitSha, (stage, ct) =>
            ToolProcess.RunAsync(Executable, ["--headless", "--path", project, "--export-release", Preset,
                Path.Combine(stage, "game.exe")], ct, project), token, sourceDirectory, "godot");
    }
}
