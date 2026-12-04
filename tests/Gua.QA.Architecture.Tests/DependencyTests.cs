using System.Xml.Linq;
using Xunit;

namespace Gua.QA.Architecture.Tests;

public sealed class DependencyTests
{
    [Fact]
    public void ProductionProjectGraphIsAcyclicAndDoesNotDependOnEntryPoints()
    {
        DirectoryInfo? root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Gua.QA.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var projects = Directory.GetFiles(Path.Combine(root.FullName, "src"), "*.csproj", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetFileNameWithoutExtension(p)!, p => p, StringComparer.Ordinal);
        Assert.NotEmpty(projects);
        var graph = projects.ToDictionary(p => p.Key!, p =>
            XDocument.Load(p.Value).Descendants("ProjectReference")
                .Select(e => Path.GetFileNameWithoutExtension(
                    ((string?)e.Attribute("Include") ?? throw new InvalidDataException("Missing Include")).Replace('\\', '/')))
                .ToArray(), StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in graph.Keys) Visit(name);
        void Visit(string name)
        {
            if (visited.Contains(name)) return;
            Assert.True(active.Add(name), $"Dependency cycle at {name}");
            foreach (var dependency in graph[name])
            {
                Assert.True(graph.ContainsKey(dependency), $"Unknown project: {dependency}");
                Assert.NotEqual("Gua.QA.Cli", dependency);
                if (name != "Gua.QA.Cli") Assert.NotEqual("Gua.QA.Runner", dependency);
                Visit(dependency);
            }
            active.Remove(name);
            visited.Add(name);
        }
    }
}
