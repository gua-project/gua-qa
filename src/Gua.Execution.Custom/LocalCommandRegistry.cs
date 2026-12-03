using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gua.Execution.Custom;

/// <summary>The host fixes the registry and product root. Jobs may select only a registered ID.</summary>
public sealed class LocalCommandRegistry
{
    private sealed record Command(string Executable, string[] Arguments, string EntryPoint);
    private readonly Dictionary<string, Command> commands;
    private readonly string path;
    private readonly string productRoot;

    public LocalCommandRegistry(string registryFile, string productRoot)
    {
        if (!Path.IsPathFullyQualified(registryFile)) throw new ArgumentException("Expected a host registry path.");
        path = Path.GetFullPath(registryFile);
        this.productRoot = productRoot;
        commands = JsonSerializer.Deserialize<Dictionary<string, Command>>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
            RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException("Empty command registry.");
    }

    public IBuildProvider Select(string id) => commands.TryGetValue(id, out var command) && command != null
        ? new Builder(this, command) : throw new KeyNotFoundException("Unregistered build command.");

    private sealed record Builder(LocalCommandRegistry Registry, Command Command) : IBuildProvider
    {
        public Task<Product> BuildAsync(string sourceDirectory, string commitSha, CancellationToken token)
        {
            var project = Product.Resolve(sourceDirectory, ".");
            if (Product.IsWithin(project, Registry.path) || !Path.IsPathFullyQualified(Command.Executable) ||
                Product.IsWithin(project, Command.Executable) || !File.Exists(Command.Executable))
                throw new InvalidDataException("Registry and executable must be locally configured outside the checkout.");
            if (Command.Arguments.Any(a => a == null || a.Contains('\0')))
                throw new InvalidDataException("Invalid command argument.");
            return ProductPublication.CreateAsync(Registry.productRoot, Command.EntryPoint, commitSha, (stage, ct) =>
                ToolProcess.RunAsync(Command.Executable, Command.Arguments, ct, project,
                    new Dictionary<string, string> { ["GUA_BUILD_OUTPUT"] = stage }), token, project);
        }
    }
}
