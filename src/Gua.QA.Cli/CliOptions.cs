namespace Gua.QA.Cli;

// Short forms and long options share a single value per field. A positional
// argument never silently replaces a named option, or vice versa.
internal sealed class CliOptions
{
    private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);
    internal List<string> GameArgs { get; } = [];
    internal List<string> AdapterArgs { get; } = [];

    internal static CliOptions Parse(string[] args, string[] positions, string[] options, string[]? flags = null)
    {
        var result = new CliOptions();
        int position = 0;
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i], value;
            if (!key.StartsWith("--", StringComparison.Ordinal))
            {
                if (position == positions.Length) throw new InvalidDataException("Unexpected positional argument.");
                value = key;
                key = positions[position++];
            }
            else if (flags?.Contains(key) == true) value = "true";
            else
            {
                if (key != "--config" && !options.Contains(key)) throw new InvalidDataException($"Unknown option: {key}");
                if (++i == args.Length) throw new InvalidDataException($"Missing value for {key}.");
                value = args[i];
                if (key == "--game-arg") { result.GameArgs.Add(value); continue; }
                if (key == "--adapter-arg") { result.AdapterArgs.Add(value); continue; }
                if (value.StartsWith("--", StringComparison.Ordinal)) throw new InvalidDataException($"Missing value for {key}.");
            }
            if (string.IsNullOrWhiteSpace(value) || !result.values.TryAdd(key, value))
                throw new InvalidDataException($"Empty or duplicate {key}.");
        }
        return result;
    }

    internal string? Take(string key) => values.Remove(key, out var value) ? value : null;
    internal string Require(string key) => Take(key) ?? throw new InvalidDataException($"Specify {key}.");
    internal bool Has(string key) => values.ContainsKey(key);
    internal string ConfigPath() => Path.GetFullPath(Take("--config") ?? "gua-qa.json");

    internal void EnsureEmpty()
    {
        if (values.Count != 0) throw new InvalidDataException($"Unexpected option: {values.Keys.First()}.");
    }
}

internal sealed record RunOptions(string? Config, string? Profile, string? UiProject)
{
    internal static RunOptions Parse(string[] args)
    {
        var options = CliOptions.Parse(args, ["target"], ["--profile", "--ui-project"]);
        string? name = options.Take("--profile"), project = options.Take("--ui-project");
        if (options.Take("target") is { } target)
        {
            if (name != null || project != null) throw new InvalidDataException("Specify a single run target.");
            // A directory with the same name as a profile must never change what gets executed.
            if (target is "." or ".." || target.IndexOfAny(['/', '\\']) >= 0 ||
                target.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) project = target;
            else name = target;
        }
        if (project != null)
        {
            if (name != null || options.Has("--config"))
                throw new InvalidDataException("A UI project cannot be combined with a profile or configuration.");
            return new(null, null, project);
        }
        if (name != null) Settings.CheckId(name);
        return new(options.ConfigPath(), name, null);
    }
}
