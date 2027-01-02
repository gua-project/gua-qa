using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Execution;
using Gua.Execution.Cloud;
using Gua.QA.Cli.Analysis;
using Gua.QA.Runner;
using Gua.Reporting.Cloud;

namespace Gua.QA.Cli;

internal static class Program
{
    private const string Usage = """
        gua-qa init [<game>] [--name <id>] [--type <type>] [--config <file>]
        gua-qa profile add <id> <type> [--from <id>] [--config <file>]
        gua-qa profile default <id> [--config <file>]
        gua-qa profile refresh [<id>] [--reviewed-sha256 <digest>] [--config <file>]
        gua-qa profile --help
        gua-qa validate [--config <file>]
        gua-qa status [--config <file>] [--check-devices]
        gua-qa run [<id> | --profile <id>] [--config <file>] [--analyze [--allow-external-ai]]
        gua-qa run ./path/to/ui-project
        gua-qa run --ui-project <project-directory-or-csproj>
        gua-qa baseline review [<id>] [--run <id>] [--checkpoint <id>] [--config <file>] [--no-open]
        Config defaults to ./gua-qa.json. Run uses the default or sole profile when the ID is omitted.
        gua-qa cloud-auth register --origin <https-origin> --project <project> --name <name>
        gua-qa cloud-auth store [--origin <https-origin>] --project <project>
        gua-qa cloud enable (<id> | --profile <id> | --ui-project <path>) [--project <project>] [--runner-id <id>] [--origin <https-origin>] [--config <file>]
        gua-qa schema
        gua-qa analyze --run <id> [--compare <id>] [--config <file>] [--allow-external-ai]
        gua-qa analyze --help
        gua-qa playtest import|preview|send|retry ...
        gua-qa playtest --help
        gua-qa listen --config <gua-qa.json>
        gua-qa device register|update --config <gua-qa.json> --name <name> --device <runtime-device.json>
        gua-qa artifacts send --config <file> --run <id> --kind report|video|image|log --reviewed-sha256 <digest>
        gua-qa artifacts send --config <file> --run <id> --checkpoint <id> --role actual|expected|diff --reviewed-sha256 <digest>
        gua-qa artifacts send|retry --config <file> --run <id> --playtest-approval <file>
        gua-qa baseline approve --config <file> --profile <id> --run <id> --checkpoint <id> --reviewed-sha256 <digest>
        gua-qa baseline import --config <file> --profile <id> --png <file> --approval <json> [--checkpoint <id>]
        gua-qa baseline approve --config <file> --profile <id> --png <file> --reviewed-sha256 <digest>
        gua-qa runs send|retry --config <file> --run <id>
        gua-qa artifacts retry --config <file>
        gua-qa --version
        """;

    private static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        // Remove the dedicated BYOK key before any game, build tool, adapter or decoder is started.
        var analysisKey = Environment.GetEnvironmentVariable(OpenAiAnalysis.KeyVariable);
        Environment.SetEnvironmentVariable(OpenAiAnalysis.KeyVariable, null);
        if (string.IsNullOrWhiteSpace(analysisKey)) analysisKey = null;
        if (args is ["analyze", ..]) return await AnalyzeCommand.ExecuteAsync(args[1..], analysisKey, stop.Token);
        if (args is ["playtest", ..]) return await PlaytestCommand.ExecuteAsync(args[1..], stop.Token);
        if (args is ["run", "--help" or "-h"])
        {
            Console.WriteLine("""
                gua-qa run [<id> | --profile <id>] [--config <file>] [--analyze [options]]
                gua-qa run ./path/to/ui-project
                gua-qa run --ui-project <project-directory-or-csproj>
                Without an ID, run uses the default or sole profile in ./gua-qa.json.
                With multiple profiles, choose one in a terminal or set 'gua-qa profile default <id>'.
                Prefix UI project directories with ./ to distinguish them from profile IDs.
                See 'gua-qa analyze --help' for optional analysis.
                """);
            return 0;
        }
        AnalyzeCommand? afterRun = null;
        if (args is ["run", ..] && Array.IndexOf(args, "--analyze") is > 0 and var index)
        {
            try { afterRun = AnalyzeCommand.Parse(args[(index + 1)..], true); }
            catch (InvalidDataException) { Console.Error.WriteLine(AnalyzeCommand.Usage); return 2; }
            args = args[..index];
        }
        if (args is ["init", ..]) return await ProfileCommand.ExecuteAsync("init", args[1..], stop.Token);
        if (args is ["profile", "add" or "default" or "refresh", ..])
            return await ProfileCommand.ExecuteAsync(args[1], args[2..], stop.Token);
        if (args is ["profile", "--help" or "-h"]) { Console.WriteLine(ProfileCommand.Usage); return 0; }
        if (args is ["baseline", "review", ..]) return await BaselineReviewCommand.ExecuteAsync(args[2..], stop.Token);
        if (args is ["status", ..]) return await StatusCommand.ExecuteAsync(args[1..], stop.Token);
        if (args is ["validate"]) args = ["validate", "--config", "gua-qa.json"];
        if (args is ["schema"])
        {
            using var schema = typeof(Program).Assembly.GetManifestResourceStream("gua-qa-v1.schema.json")!;
            await schema.CopyToAsync(Console.OpenStandardOutput(), stop.Token);
            return 0;
        }
        if (args is ["--version"])
        {
            Console.WriteLine(typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion);
            return 0;
        }
        if (args is ["--help"] or ["-h"]) { Console.WriteLine(Usage); return 0; }
        if (args is ["cloud-auth", "register", "--origin", var site, "--project", var target, "--name", var runnerName])
            return await RunnerRegistration.ExecuteAsync(site, target, runnerName, stop.Token);
        if (args is ["cloud-auth", "store", "--origin", var origin, "--project", var project])
            return await CloudAuthCommand.StoreAsync(origin, project, stop.Token);
        if (args is ["cloud-auth", "store", "--project", var projectFirst, "--origin", var originLast])
            return await CloudAuthCommand.StoreAsync(originLast, projectFirst, stop.Token);
        if (args is ["cloud-auth", "store", "--project", var defaultProject])
            return await CloudAuthCommand.StoreAsync(CloudSettings.DefaultOrigin, defaultProject, stop.Token);
        if (args is ["cloud", "enable", ..])
            return await CloudEnable.ExecuteAsync(args[2..], stop.Token);
        bool deviceCommand = args is ["device", "register" or "update", "--config", _, "--name", _, "--device", _];
        bool runTransfer = args is ["runs", "send" or "retry", "--config", _, "--run", _];
        bool artifactCommand = args is ["artifacts", "retry", "--config", _] or
            ["artifacts", "send" or "retry", "--config", _, "--run", _, "--playtest-approval", _] or
            ["artifacts", "send", "--config", _, "--run", _, "--checkpoint", _, "--role", "actual" or "expected" or "diff", "--reviewed-sha256", _] or
            ["artifacts", "send", "--config", _, "--run", _, "--kind", "report" or "video" or "image" or "log", "--reviewed-sha256", _];
        bool approveBaseline = args is ["baseline", "approve", "--config", _, "--profile", _, "--png", _, "--reviewed-sha256", _] or
            ["baseline", "approve", "--config", _, "--profile", _, "--run", _, "--checkpoint", _, "--reviewed-sha256", _] or
            ["baseline", "import", "--config", _, "--profile", _, "--png", _, "--approval", _, "--checkpoint", _] or
            ["baseline", "import", "--config", _, "--profile", _, "--png", _, "--approval", _];
        if (!runTransfer && !approveBaseline && !deviceCommand && !artifactCommand &&
            args is not (["validate" or "listen", "--config", _] or ["run", ..]))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        RunOptions? run = null;
        string? runProfile = null;
        Settings config;
        try
        {
            if (args[0] == "run")
            {
                run = RunOptions.Parse(args[1..]);
                if (run.Config != null && !File.Exists(run.Config))
                    throw new InvalidDataException($"Configuration not found: {run.Config}. Use 'gua-qa init' or --config <file>.");
                config = run.UiProject != null ? await LocalUiProject.BuildAsync(run.UiProject, stop.Token)
                    : Settings.Read(run.Config!);
                runProfile = await CliPrompts.ConsoleSession().SelectProfileAsync(config, run.Profile, stop.Token);
            }
            else config = Settings.Read(args[runTransfer || deviceCommand || artifactCommand || approveBaseline ? 3 : 2]);
            if ((args[0] == "listen" || artifactCommand || runTransfer) && config.Cloud == null) throw new InvalidDataException("Cloud settings required.");
        }
        catch (OperationCanceledException) { return 4; }
        catch (Exception e) when (run?.UiProject != null && e is (IOException or Win32Exception or UnauthorizedAccessException))
        {
            Console.Error.WriteLine(e.Message); return 3;
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.Error.WriteLine(e.Message); return 2;
        }
        if (args[0] == "validate") { Console.WriteLine("Valid schemaVersion 1."); return 0; }

        try
        {
            if (approveBaseline)
            {
                if (!config.Profiles.TryGetValue(args[5], out var profile))
                    throw new InvalidDataException("Unknown profile.");
                if (args[6] == "--run")
                {
                    var scenario = profile.Test.Scenario ?? throw new InvalidDataException("Expected a visual scenario.");
                    Console.WriteLine(VisualScenarioReport.Approve(config, args[5], scenario, args[7], args[9], args[11]));
                    return 0;
                }
                var baseline = profile.Test.Baseline;
                if (args.Length == 12)
                {
                    var scenario = profile.Test.Scenario;
                    var point = scenario?.Checkpoints.FirstOrDefault(c => c.Id == args[11]);
                    baseline = point == null ? null : scenario!.Baseline(point);
                }
                var cache = new LocalBaselines(config.StateDirectory, baseline ?? throw new InvalidDataException("Expected a configured baseline."), config.Cloud);
                if (args[1] == "import")
                {
                    var approval = cache.ReviewedRecord(args[9], config.Cloud?.Project);
                    using var input = File.OpenRead(args[7]);
                    cache.StoreReviewed(approval, input, true);
                    Console.WriteLine(approval.Sha256.ToLowerInvariant());
                }
                else Console.WriteLine(cache.Approve(args[7], args[9]));
                return 0;
            }
            if (runTransfer)
            {
                using var client = Connect(config.Cloud!, RunnerPermissions.SubmitRuns);
                var queue = new RunOutbox(config.StateDirectory);
                if (args[1] == "retry" && (await new Gua.Reporting.LocalReport(Path.Combine(config.StateDirectory, "runs"),
                        args[5]).ReadEnvelopeAsync(stop.Token)).TestType == "playtest")
                    await PlaytestDelivery.SendSummaryAsync(config, args[5], client, stop.Token);
                else await queue.SendQaAsync(args[5], client, args[1] == "retry", stop.Token);
                Console.WriteLine(args[5]);
                return 0;
            }
            if (artifactCommand)
            {
                using var client = Connect(config.Cloud!, RunnerPermissions.SubmitRuns);
                var outbox = new ArtifactOutbox(config.StateDirectory, client);
                if (args.Length == 8)
                    await PlaytestDelivery.DeliverAsync(config, args[5], client, args[7], args[1] == "retry", stop.Token);
                else if (args[1] == "retry") await outbox.RetryAsync(stop.Token);
                else if (args[6] == "--checkpoint")
                    Console.WriteLine(await outbox.SendReviewedVisualAsync(args[5], args[7], args[9], args[11], stop.Token));
                else Console.WriteLine(await outbox.SendReviewedAsync(args[5], args[7], args[9], stop.Token));
                return 0;
            }
            var keys = new MacRuntimeKeyStore();
            var registry = new DeviceRegistry(Path.Combine(config.StateDirectory, "registered-devices"), keys);
            if (deviceCommand)
            {
                using var file = File.OpenRead(args[7]);
                var device = await JsonSerializer.DeserializeAsync<RuntimeDevice>(file, Settings.Json, stop.Token)
                    ?? throw new InvalidDataException("Missing runtime device.");
                await registry.RegisterAsync(args[5], device, args[1] == "update", stop.Token);
                return 0;
            }
            using var http = new HttpClient();
            using var reporter = config.Cloud is {} cloud && (args[0] == "listen"
                ? config.Profiles.Values.Any(p => p.Output == "cloud") : config.Profiles[runProfile!].Output == "cloud")
                ? Connect(cloud, RunnerPermissions.SubmitRuns) : null;
            using var reader = config.Cloud is {} source && (args[0] == "listen" ||
                config.Profiles[runProfile!].Test.Scenario?.BaselineBranch != null || config.Profiles[runProfile!].Test.Baseline?.BaselineBranch != null)
                ? Connect(source, RunnerPermissions.ReadBaselines) : null;
            LocalJobProfile Bind(string id)
            {
                var profile = config.Profiles[id];
                IDeviceProvider device = profile.Ios is {} ios
                    ? new IosDevice(registry.Load(ios.Name), ios.BundleId, keys)
                    : new LocalProcessDevice(profile.DeviceId!.Value, profile.GameArguments ?? []);
                StartMode mode = profile.Ios?.Mode == "attach" ? new StartMode.AttachRuntime() : new StartMode.Launch();
                return new(config.Cloud?.Project ?? "local", id,
                    new ExecutionHost(Path.Combine(config.StateDirectory, "devices"), config.ProductRoot),
                    profile.BindProduct(config, http), device,
                    mode, TimeSpan.FromSeconds(profile.TimeoutSeconds),
                    new ProfileTest(config, id, profile, reporter, args[0] == "listen", reader).ExecuteAsync, profile.AllowGitHubSource);
            }
            if (args[0] == "listen")
            {
                using var jobs = Connect(config.Cloud!, RunnerPermissions.WorkJobs);
                var worker = new CloudJobWorker(jobs, Path.Combine(config.StateDirectory, "jobs"), config.Profiles.Keys.Select(Bind));
                await worker.ListenAsync(stop.Token);
                return 0;
            }
            var selected = Bind(runProfile!);
            var assignment = new JobAssignment("local", "local", selected.Id);
            var runId = Guid.NewGuid().ToString("N");
            var result = await selected.Prepare(assignment)!(new(assignment, runId), stop.Token);
            // Only a local invocation may opt in. The device and game have already been released.
            if (afterRun != null) await afterRun.AnalyzeAsync(config.StateDirectory, runId, analysisKey, stop.Token);
            return result.ExitCode == 0 ? 0 : 1;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 4; }
        catch (TimeoutException e) { Console.Error.WriteLine(e.Message); return 5; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException
            or NotSupportedException or InvalidOperationException or Win32Exception or ArgumentException or KeyNotFoundException
            or OperationCanceledException or JsonException or System.Security.Cryptography.CryptographicException)
        {
            Console.Error.WriteLine(e.Message); return 3;
        }
    }

    private static RunnerCloudClient Connect(CloudSettings config, RunnerPermissions permissions) =>
        new(new RunnerEndpoint(config.Origin, config.Project), config.RunnerId, permissions);
}
