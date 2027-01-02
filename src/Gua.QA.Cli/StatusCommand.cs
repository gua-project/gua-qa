using System.Net.WebSockets;
using System.Text.Json;
using Gua.Execution;

namespace Gua.QA.Cli;

internal static class StatusCommand
{
    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken token)
    {
        if (args is ["--help" or "-h"])
        {
            Console.WriteLine("gua-qa status [--config <file>] [--check-devices]\n--check-devices connects to registered iOS runtimes using the macOS Keychain.");
            return 0;
        }
        try
        {
            var options = CliOptions.Parse(args, [], [], ["--check-devices"]);
            bool useDefault = !options.Has("--config");
            string path = options.ConfigPath();
            if (useDefault && !File.Exists(path))
            {
                Console.WriteLine("Configuration  No gua-qa.json. Run 'gua-qa init' to configure a game.");
                await LastRunAsync(Path.GetFullPath("artifacts/gua-qa"), Console.Out, token);
                return 0;
            }
            var settings = Settings.Read(path);
            await WriteAsync(settings, options.Has("--check-devices"), Console.Out, token);
            return 0;
        }
        catch (OperationCanceledException) { return 4; }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException or IOException
            or UnauthorizedAccessException or NotSupportedException)
        {
            Console.Error.WriteLine(e.Message); return 2;
        }
    }

    internal static async Task WriteAsync(Settings settings, bool checkDevices, TextWriter output, CancellationToken token)
    {
        output.WriteLine($"Configuration  {settings.ConfigurationPath}");
        output.WriteLine($"Cloud          {(settings.Cloud == null ? "Disabled" : $"Configured ({settings.Cloud.Project})")}");
        output.WriteLine($"Default        {settings.EffectiveDefault ?? "(none)"}");
        output.WriteLine();
        int width = Math.Max(7, settings.Profiles.Keys.Max(id => id.Length));
        output.WriteLine($"  {"Profile".PadRight(width)}  {"Type",-8}  {"Output",-6}  Local checks");
        var hashes = new Dictionary<(string, string), string>();
        var devices = new Dictionary<string, string>();
        foreach (var (name, profile) in settings.Profiles)
        {
            token.ThrowIfCancellationRequested();
            var checks = new List<string>();
            try
            {
                if (profile.Source is Existing product)
                {
                    var key = (product.ProductPath, product.EntryPoint);
                    if (!hashes.TryGetValue(key, out string? digest))
                        hashes[key] = digest = (await Product.InspectAsync(settings.ProductRoot, product.ProductPath, product.EntryPoint, token)).Sha256;
                    if (!digest.Equals(product.Sha256, StringComparison.OrdinalIgnoreCase))
                        checks.Add($"Build changed (review with gua-qa profile refresh {name})");
                }
                else
                {
                    checks.Add(profile.Source is Artifact ? "Download required" : "Build required");
                    string? tool = profile.Source switch
                    {
                        Godot godot => godot.Editor, Unity unity => unity.Editor, Custom custom => custom.RegistryFile, _ => null
                    };
                    if (tool != null && !File.Exists(tool)) checks.Add("Missing build tool or registry");
                }
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                checks.Add("Missing or invalid product");
            }
            if (profile.Test.Executable is { } adapter && !File.Exists(adapter)) checks.Add("Missing adapter");
            if (profile.Test.Assembly is { } assembly && !File.Exists(assembly)) checks.Add("Missing test DLL");
            if (profile.Ios is { } ios)
            {
                if (!devices.TryGetValue(ios.Name, out string? state))
                    devices[ios.Name] = state = await DeviceStateAsync(ios.Name);
                checks.Add($"{ios.Name}: {state}");
            }
            else if (Reserved(profile.DeviceId!.Value)) checks.Add("Device reserved");
            string marker = name == settings.EffectiveDefault ? "*" : " ";
            string status = checks.Count == 0 ? "Ready" : string.Join(", ", checks);
            output.WriteLine($"{marker} {name.PadRight(width)}  {profile.Test.Type,-8}  {profile.Output,-6}  {status}");
        }
        await LastRunAsync(settings.StateDirectory, output, token);

        bool Reserved(Guid id) => File.Exists(Path.Combine(settings.StateDirectory, "devices", $"{id:D}.lock"));

        async Task<string> DeviceStateAsync(string name)
        {
            var keys = new MacRuntimeKeyStore();
            var registry = new DeviceRegistry(Path.Combine(settings.StateDirectory, "registered-devices"), keys);
            RuntimeDevice device;
            try { device = registry.Load(name); }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
            {
                return "Missing or invalid registration";
            }
            if (Reserved(device.DeviceId)) return "Device reserved";
            if (!checkDevices) return "Registered (connection not checked)";
            if (!OperatingSystem.IsMacOS()) return "Connection check requires macOS";
            try
            {
                using var connection = await RuntimeConnection.ConnectAsync(device, keys, token);
                return "Online";
            }
            catch (Exception e) when (e is WebSocketException or HttpRequestException or IOException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                return "Offline or unreachable";
            }
            catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException)
            {
                return "Runtime verification failed";
            }
        }
    }

    private static async Task LastRunAsync(string stateDirectory, TextWriter output, CancellationToken token)
    {
        var last = await LocalRuns.LatestAsync(stateDirectory, null, token);
        output.WriteLine();
        output.WriteLine(last == null ? "Last run       (none)" :
            $"Last run       {last.Environment.ProfileId}  {last.Status}  {last.FinishedAt:u}  {last.RunId}");
    }
}
