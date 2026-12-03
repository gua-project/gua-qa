namespace Gua.Execution.Unity;

public enum UnityPlayerTarget { Windows64, Linux64 }

/// <summary>Builds the configured scenes with the locally installed Unity Editor.</summary>
public sealed record UnityBuildProvider(string Editor, UnityPlayerTarget Target, string ProductRoot,
    string ProjectDirectory = ".") : IBuildProvider
{
    public Task<Product> BuildAsync(string sourceDirectory, string commitSha, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(Editor) || !File.Exists(Editor) || Product.IsWithin(sourceDirectory, Editor))
            throw new ArgumentException("Expected an installed Unity Editor outside the checkout.", nameof(Editor));
        var project = Product.Resolve(sourceDirectory, ProjectDirectory);
        Product.Resolve(project, "ProjectSettings/ProjectVersion.txt");
        var (target, option, entry) = Target switch
        {
            UnityPlayerTarget.Windows64 => ("Win64", "-buildWindows64Player", "Game.exe"),
            UnityPlayerTarget.Linux64 => ("Linux64", "-buildLinux64Player", "Game.x86_64"),
            _ => throw new ArgumentOutOfRangeException(nameof(Target))
        };
        return ProductPublication.CreateAsync(ProductRoot, entry, commitSha, (stage, ct) =>
            ToolProcess.RunAsync(Editor, ["-batchmode", "-nographics", "-quit", "-projectPath", project,
                "-buildTarget", target, option, Path.Combine(stage, entry), "-logFile", "-"], ct, project),
            token, sourceDirectory);
    }
}
