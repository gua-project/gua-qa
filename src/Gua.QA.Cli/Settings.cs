using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Gua.Cloud.Client;
using Gua.Execution;
using Gua.Execution.Custom;
using Gua.Execution.Godot;
using Gua.Execution.Unity;
using Gua.Reporting;

namespace Gua.QA.Cli;

internal sealed record Settings(int SchemaVersion, string ProductRoot, string StateDirectory,
    Dictionary<string, Profile> Profiles, CloudSettings? Cloud = null, [property: JsonPropertyName("$schema")] string? Schema = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DefaultProfile = null)
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true, AllowOutOfOrderMetadataProperties = true
    };

    internal static Settings Read(string path)
    {
        using var file = File.OpenRead(path);
        return Read(file);
    }

    internal string? ConfigurationPath { get; init; }

    internal static Settings Read(FileStream file)
    {
        if (file.Length > 1024 * 1024) throw new InvalidDataException("Configuration exceeds 1 MiB.");
        var config = JsonSerializer.Deserialize<Settings>(file, Json) ?? throw new InvalidDataException("Empty configuration.");
        if (config.SchemaVersion != 1) throw new InvalidDataException("Expected schemaVersion 1.");
        if (!Path.IsPathFullyQualified(config.ProductRoot) || !Path.IsPathFullyQualified(config.StateDirectory))
            throw new InvalidDataException("productRoot and stateDirectory must be absolute.");
        if (config.Profiles.Count is < 1 or > 32) throw new InvalidDataException("Expected 1–32 profiles.");
        if (config.DefaultProfile != null && !config.Profiles.ContainsKey(config.DefaultProfile))
            throw new InvalidDataException("defaultProfile must name an existing profile.");
        if (config.Cloud is {} cloud)
        {
            _ = new RunnerEndpoint(cloud.Origin, cloud.Project);
            CheckId(cloud.RunnerId);
        }
        foreach (var (id, profile) in config.Profiles)
        {
            CheckId(id);
            if (profile == null) throw new InvalidDataException("Null profile.");
            profile.Validate(config);
        }
        return config with { ConfigurationPath = file.Name };
    }

    internal string? EffectiveDefault => DefaultProfile ?? (Profiles.Count == 1 ? Profiles.Keys.Single() : null);

    internal static void CheckId(string value)
    {
        if (!Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{1,128}\z")) throw new InvalidDataException("Invalid identifier.");
    }

    internal static void Hash(string? value, int length)
    {
        if (value == null || value.Length != length || !value.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid digest.");
    }

    internal static void Relative(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Split('/', '\\').Contains(".."))
            throw new InvalidDataException("Expected a relative path inside the configured root.");
    }
}

internal sealed record CloudSettings(string Project, string RunnerId, string Origin = CloudSettings.DefaultOrigin)
{
    internal const string DefaultOrigin = "https://cloud.gua-project.dev/";
}
internal sealed record TestSpec(string Type, string? Executable = null, string[]? Arguments = null, string? Assembly = null,
    VisualBaseline? Baseline = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VisualScenario? Scenario = null);

internal sealed record CheckpointSpec(string Id, string? Sha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VisualTarget? Target = null);
internal sealed record VisualScenario(string Environment, int Width, int Height, CheckpointSpec[] Checkpoints, string? BaselineBranch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VisualViewport? Viewport = null)
{
    public VisualBaseline Baseline(CheckpointSpec point)
    {
        if (point.Target is not {} target) return new(point.Id, Environment, Width, Height, point.Sha256, BaselineBranch);
        // Keep the Cloud name within 128 characters even for long IDs. The environment,
        // branch and physical crop dimensions are already separate parts of the key.
        var identity = JsonSerializer.SerializeToUtf8Bytes(new { point.Id, targetId = target.Id, target.State, Width, Height });
        var name = "component-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(identity));
        return new(name, Environment, target.Width, target.Height, point.Sha256, BaselineBranch);
    }
}
internal sealed record IosTarget(string Name, string BundleId, string Mode = "launch");
internal sealed record Profile(Source Source, TestSpec Test, Guid? DeviceId = null, string Output = "local", int TimeoutSeconds = 300,
    string[]? GameArguments = null, bool AllowGitHubSource = false, IosTarget? Ios = null,
    bool IncludeRepositoryPaths = false, bool DeclarePlaytestRecording = false)
{
    internal IProductProvider BindProduct(Settings settings, HttpClient http)
    {
        var product = Source.Bind(settings, http);
        return IncludeRepositoryPaths && Test.Type == "ui" && product is GitBuild git
            ? git with { CaptureSourceFiles = true } : product;
    }

    internal void Validate(Settings config)
    {
        if ((Ios == null) == (DeviceId == null) || DeviceId == Guid.Empty || TimeoutSeconds is < 1 or > 86400 || Output is not ("local" or "cloud"))
            throw new InvalidDataException("Invalid deviceId, timeoutSeconds or output.");
        if (Ios != null && (GameArguments != null || Test.Type == "process" || Ios.Mode is not ("launch" or "attach") ||
            !Regex.IsMatch(Ios.Name, @"\A[a-z0-9][a-z0-9_-]{0,47}\z") || Guid.TryParse(Ios.Name, out _) ||
            !Regex.IsMatch(Ios.BundleId, @"\A[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+\z")))
            throw new InvalidDataException("Invalid registered iOS target or incompatible test.");
        if (GameArguments?.Any(a => a == null || a.Contains('\0')) == true ||
            Test.Arguments?.Any(a => a == null || a.Contains('\0')) == true) throw new InvalidDataException("Invalid argument.");
        if (Test.Baseline is {} baseline)
        {
            if (Test.Type != "visual") throw new InvalidDataException("A visual baseline requires a visual adapter.");
            baseline.Validate();
        }
        if (Test.Scenario is {} scenario)
        {
            if (Test.Type != "visual" || Test.Baseline != null || scenario.Checkpoints.Length == 0)
                throw new InvalidDataException("A visual scenario requires checkpoints and cannot specify a single baseline.");
            if (scenario.Width <= 0 || scenario.Height <= 0) throw new InvalidDataException("Invalid screenshot dimensions.");
            scenario.Viewport?.Validate(scenario.Width, scenario.Height);
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var point in scenario.Checkpoints)
            {
                if (point == null || !ids.Add(point.Id)) throw new InvalidDataException("Invalid or duplicate checkpoint.");
                Settings.CheckId(point.Id);
                if (point.Target is {} target)
                {
                    Settings.CheckId(target.Id);
                    Settings.CheckId(target.State);
                    new VisualCrop(0, 0, target.Width, target.Height).Validate(
                        scenario.Viewport?.Width ?? scenario.Width, scenario.Viewport?.Height ?? scenario.Height);
                }
                scenario.Baseline(point).Validate();
            }
        }
        if (Test.Assembly != null)
        {
            if (Test.Type != "ui" || Test.Executable != null || Test.Arguments != null ||
                !Path.IsPathFullyQualified(Test.Assembly) || !Test.Assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Expected a local UI test assembly with an absolute DLL path.");
        }
        else if (Test.Type == "process")
        {
            if (Test.Executable != null || Test.Arguments != null || Output == "cloud")
                throw new InvalidDataException("A process test uses local output and the game's exit code.");
        }
        else if (Test.Type is not ("ui" or "visual" or "playtest") || !Path.IsPathFullyQualified(Test.Executable ?? ""))
            throw new InvalidDataException("Expected a supported test type and a registered absolute adapter executable.");
        if (Output == "cloud" && config.Cloud == null) throw new InvalidDataException("Cloud output requires cloud settings.");
        Source.Validate();
        if (AllowGitHubSource && (Source is not GitSource git || !git.Repository.StartsWith("https://github.com/", StringComparison.Ordinal)))
            throw new InvalidDataException("allowGitHubSource requires a GitHub build provider.");
    }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "provider")]
[JsonDerivedType(typeof(Existing), "existing")]
[JsonDerivedType(typeof(Artifact), "ci")]
[JsonDerivedType(typeof(Godot), "godot")]
[JsonDerivedType(typeof(Unity), "unity")]
[JsonDerivedType(typeof(Custom), "custom")]
internal abstract record Source
{
    internal abstract void Validate();
    internal abstract IProductProvider Bind(Settings settings, HttpClient http);
}

internal sealed record Existing(string ProductPath, string EntryPoint, string Sha256, string? CommitSha = null) : Source
{
    internal override void Validate()
    {
        Settings.Relative(ProductPath);
        Settings.Relative(EntryPoint);
        Settings.Hash(Sha256, 64);
        if (CommitSha != null) Settings.Hash(CommitSha, 40);
    }
    internal Product ToProduct() => new(ProductPath, EntryPoint, Sha256, CommitSha);
    internal override IProductProvider Bind(Settings settings, HttpClient http) => new ExistingProduct(ToProduct());
}

internal sealed record Artifact(Uri Archive, string ArchiveSha256, string EntryPoint, string? CommitSha = null) : Source
{
    internal override void Validate()
    {
        if (!Archive.IsAbsoluteUri || Archive.Scheme != "https" || Archive.UserInfo.Length != 0)
            throw new InvalidDataException("Expected an HTTPS archive URL.");
        Settings.Relative(EntryPoint);
        Settings.Hash(ArchiveSha256, 64);
        if (CommitSha != null) Settings.Hash(CommitSha, 40);
    }
    internal override IProductProvider Bind(Settings settings, HttpClient http) =>
        new CiArtifactProvider(http, Archive, ArchiveSha256, settings.ProductRoot, EntryPoint, CommitSha);
}

internal abstract record GitSource(string Repository, string TrustedRef, string CommitSha) : Source
{
    internal override void Validate()
    {
        if (!Path.IsPathFullyQualified(Repository) && !Regex.IsMatch(Repository, @"\Ahttps://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9_-][A-Za-z0-9_.-]*\z"))
            throw new InvalidDataException("Expected a local repository or GitHub HTTPS URL.");
        if (!Regex.IsMatch(TrustedRef, @"\Arefs/(heads|tags)/.+\z")) throw new InvalidDataException("Expected a branch or tag ref.");
        Settings.Hash(CommitSha, 40);
    }
    internal abstract IBuildProvider Builder(string productRoot);
    internal override IProductProvider Bind(Settings settings, HttpClient http) =>
        new GitBuild(Repository, TrustedRef, CommitSha, Path.Combine(settings.StateDirectory, "scratch"), Builder(settings.ProductRoot));
}

internal sealed record Godot(string Repository, string TrustedRef, string CommitSha, string Editor, string Preset,
    string ProjectDirectory = ".") : GitSource(Repository, TrustedRef, CommitSha)
{
    internal override void Validate()
    {
        base.Validate();
        Settings.Relative(ProjectDirectory);
        if (!Path.IsPathFullyQualified(Editor) || string.IsNullOrWhiteSpace(Preset)) throw new InvalidDataException("Invalid Godot editor or preset.");
    }
    internal override IBuildProvider Builder(string productRoot) => new GodotWindowsBuildProvider(Editor, Preset, productRoot, ProjectDirectory);
}

internal sealed record Unity(string Repository, string TrustedRef, string CommitSha, string Editor, string Target,
    string ProjectDirectory = ".") : GitSource(Repository, TrustedRef, CommitSha)
{
    internal override void Validate()
    {
        base.Validate();
        Settings.Relative(ProjectDirectory);
        if (!Path.IsPathFullyQualified(Editor) || Target is not ("windows64" or "linux64")) throw new InvalidDataException("Invalid Unity editor or target.");
    }
    internal override IBuildProvider Builder(string productRoot) => new UnityBuildProvider(Editor,
        Target == "windows64" ? UnityPlayerTarget.Windows64 : UnityPlayerTarget.Linux64, productRoot, ProjectDirectory);
}

internal sealed record Custom(string Repository, string TrustedRef, string CommitSha, string RegistryFile, string CommandId)
    : GitSource(Repository, TrustedRef, CommitSha)
{
    internal override void Validate()
    {
        base.Validate();
        Settings.CheckId(CommandId);
        if (!Path.IsPathFullyQualified(RegistryFile)) throw new InvalidDataException("Expected an absolute command registry path.");
    }
    internal override IBuildProvider Builder(string productRoot) => new LocalCommandRegistry(RegistryFile, productRoot).Select(CommandId);
}
