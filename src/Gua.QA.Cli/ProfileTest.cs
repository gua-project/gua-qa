using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Execution;
using Gua.Reporting;
using Gua.Execution.Cloud;

namespace Gua.QA.Cli;

internal sealed class ProfileTest(Settings settings, string profileId, Profile profile, RunnerCloudClient? reporter, bool cloudAssignment, RunnerCloudClient? baselineReader = null)
{
    internal async Task<JobResult> ExecuteAsync(JobAttempt attempt, Gua.Execution.ExecutionContext context, CancellationToken token)
    {
        var report = new LocalReport(Path.Combine(settings.StateDirectory, "runs"), attempt.RunId);
        string directory = report.DirectoryPath;
        var startedAt = DateTimeOffset.UtcNow;
        var session = context.Session as ILaunchedProcessSession;
        List<ArtifactReference> baselines = [];
        Dictionary<string, BaselineSupply> supplies = [];
        int exit;
        if (profile.Test.Type == "process")
            exit = await session!.WaitForExitAsync(token);
        else
            exit = await RunAdapterAsync(attempt, context, session?.ProcessId, directory, baselines, supplies, token);
        if (exit is < 0 or > 99) exit = 1;
        IReadOnlyList<ArtifactReference> artifacts;
        UiCaseSummary? uiCases = null;
        if (profile.Test.Assembly != null)
            (exit, artifacts, uiCases) = await UiTestAssembly.ReadResultAsync(report, exit, token);
        else
        {
            artifacts = await report.ReadAdapterArtifactsAsync(token);
            if (profile.Test.Type == "ui" && artifacts.Where(a => a.Kind == "ui-test-results").Take(2).ToArray() is [var trx])
            {
                using var input = report.OpenArtifact(trx.Path);
                uiCases = TrxCaseSummary.Read(input, token);
            }
        }
        if (exit == 0 && uiCases?.Failed > 0) exit = 1;
        var checkpoints = profile.Test.Scenario is {} scenario
            ? VisualScenarioReport.Read(report, scenario, artifacts, baselines, supplies)
            : profile.Test.Baseline is {} single && supplies[single.Name].Branch != null
                ? VisualScenarioReport.Read(report, new(single.Environment, single.Width, single.Height, [new(single.Name)]),
                    artifacts, baselines, supplies, single: true) : null;
        if (exit == 0 && checkpoints?.Any(c => c.Status != "passed") == true) exit = 1;
        artifacts = [.. artifacts, .. baselines];
        var result = new { schemaVersion = 1, runId = attempt.RunId, profileId, testType = profile.Test.Type,
            commitSha = context.Product.CommitSha, sha256 = context.Product.Sha256, exitCode = exit };
        var finishedAt = DateTimeOffset.UtcNow;
        var environment = new ReportEnvironment(profileId, context.DeviceId,
            profile.Ios != null ? "iOS" : System.Runtime.InteropServices.RuntimeInformation.OSDescription, context.Product.Sha256);
        var envelope = new ReportEnvelope(attempt.RunId, profile.Test.Type, environment, context.Product.CommitSha,
            startedAt, finishedAt, exit == 0 ? "passed" : "failed", exit, artifacts,
            cloudAssignment ? attempt.Assignment.JobId : null, cloudAssignment ? attempt.Assignment.AttemptId : null, uiCases, checkpoints);
        await report.SaveAsync(envelope, token);
        string stage = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(output, result, cancellationToken: token);
            File.Move(stage, Path.Combine(directory, "result.json"));
        }
        finally { File.Delete(stage); }
        if (checkpoints != null)
            foreach (var point in checkpoints)
                Console.WriteLine($"{point.Id}: {point.Status} ({point.Reason})");
        Console.WriteLine(Path.Combine(directory, "result.json"));
        if (profile.Output == "local")
        {
            await report.SaveTransferAsync(TransferStatus.LocalOnly, token);
            return new(exit);
        }

        await report.SaveTransferAsync(TransferStatus.Pending, token);
        JobResult submitted;
        try
        {
            if (checkpoints != null)
            {
                await reporter!.SubmitRunAsync(VisualRun(envelope), token);
                submitted = new(exit, attempt.RunId);
            }
            else if (profile.Test.Type is "ui" or "visual" && !File.Exists(Path.Combine(directory, "cloud-run.json")))
            {
                var run = AnalyticsRun(attempt, envelope);
                await reporter!.SubmitRunAsync(run, token);
                submitted = new(exit, attempt.RunId);
            }
            else submitted = await SubmitCloudRunAsync(reporter!, directory, attempt, context.Product, exit, token, profile.Test.Type, uiCases);
        }
        catch
        {
            await report.SaveTransferAsync(TransferStatus.Failed, CancellationToken.None);
            throw;
        }
        await report.SaveTransferAsync(TransferStatus.Submitted, CancellationToken.None);
        return submitted;
    }

    private async Task<int> RunAdapterAsync(JobAttempt attempt, Gua.Execution.ExecutionContext context, int? pid,
        string directory, List<ArtifactReference> baselines, Dictionary<string, BaselineSupply> supplies, CancellationToken token)
    {
        var start = profile.Test.Assembly is {} assembly
            ? UiTestAssembly.StartInfo(assembly, directory)
            : new ProcessStartInfo(profile.Test.Executable!);
        start.UseShellExecute = false;
        start.WorkingDirectory = directory;
        foreach (string argument in profile.Test.Arguments ?? []) start.ArgumentList.Add(argument);
        start.Environment["GUA_QA_RUN_ID"] = attempt.RunId;
        start.Environment["GUA_QA_DEVICE_ID"] = context.DeviceId.ToString("D");
        start.Environment["GUA_QA_PROCESS_ID"] = pid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        start.Environment["GUA_QA_OUTPUT"] = directory;
        start.Environment["GUA_QA_OUTPUT_MODE"] = profile.Output;
        start.Environment["GUA_QA_PRODUCT"] = context.Product.Path;
        start.Environment["GUA_QA_BUILD_SHA256"] = context.Product.Sha256;
        start.Environment["GUA_QA_COMMIT_SHA"] = context.Product.CommitSha ?? "";
        start.Environment["GUA_QA_TRIGGER"] = attempt.Assignment.Trigger ?? "manual";
        async Task<ArtifactReference?> Prepare(VisualBaseline spec)
        {
            var supply = await BaselineSupply.ResolveAsync(settings, spec, attempt, baselineReader, start, directory, token);
            supplies.Add(spec.Name, supply);
            return supply.Image;
        }
        var baselineImage = profile.Test.Baseline is {} baseline
            ? await Prepare(baseline)
            : null;
        if (baselineImage != null) baselines.Add(baselineImage);
        start.Environment.Remove("GUA_QA_VISUAL_PLAN");
        if (profile.Test.Scenario is {} scenario)
        {
            var plan = new List<object>();
            foreach (var point in scenario.Checkpoints)
            {
                var image = await Prepare(scenario.Baseline(point));
                if (image != null) baselines.Add(image);
                plan.Add(new { point.Id, name = start.Environment["GUA_QA_BASELINE_NAME"],
                    variant = start.Environment["GUA_QA_BASELINE_VARIANT"], sha256 = image?.Sha256 });
            }
            start.Environment.Remove("GUA_QA_BASELINE_NAME");
            start.Environment.Remove("GUA_QA_BASELINE_VARIANT");
            var path = Path.Combine(directory, "visual-plan.json");
            await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(plan, Settings.Json), token);
            start.Environment["GUA_QA_VISUAL_PLAN"] = path;
        }
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Adapter failed to start.");
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            throw;
        }
        return profile.Test.Baseline != null && baselineImage == null && process.ExitCode == 0 ? 1 : process.ExitCode;
    }

    internal static JsonElement VisualRun(ReportEnvelope envelope)
    {
        var env = envelope.Environment;
        string os = env.Platform == "iOS" ? "iOS" : OperatingSystem.IsWindows() ? "Windows" :
            OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsLinux() ? "Linux" : "Other";
        string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var body = JsonSerializer.SerializeToNode(new { schemaVersion = 2, envelope.RunId, envelope.TestType,
            environment = new { env.ProfileId, env.DeviceId, platform = os, buildSha256 = env.BuildSha256.ToLowerInvariant() },
            commitSha = envelope.CommitSha?.ToLowerInvariant(), assignment = envelope.JobId == null ? null : new { envelope.JobId, envelope.AttemptId },
            startedAt = Utc(envelope.StartedAt), finishedAt = Utc(envelope.FinishedAt), envelope.Status, envelope.ExitCode,
            transferStatus = "Pending", artifacts = Array.Empty<string>(),
            visualCheckpoints = envelope.VisualCheckpoints!.Select(p => new { p.Id, p.Status, p.Reason, p.DifferentPixels,
                p.BaselineSha256, p.BaselineBranch, p.BaselineSourceCommitSha,
                baselineFailure = p.BaselineBranch == null ? null : p.BaselineFailure }) }, VisualJson)!;
        body["postProcessingComplete"] = null;
        return JsonSerializer.SerializeToElement(body);
    }

    private static readonly JsonSerializerOptions VisualJson = new(Settings.Json)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private JsonElement AnalyticsRun(JobAttempt attempt, ReportEnvelope envelope)
    {
        var exit = envelope.ExitCode;
        var environment = envelope.Environment;
        if (exit is not (0 or 1))
            throw new InvalidDataException("A nonstandard adapter exit requires a matching cloud-run.json.");
        static string Digest(object data) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data, Settings.Json)));
        string scenario = char.IsAsciiLetterOrDigit(profileId[0]) ? profileId : "profile-" + Digest(profileId);
        var runId = envelope.RunId;
        var status = exit == 0 ? "Passed" : "Failed";
        var reason = exit == 0 ? "GoalSatisfied" : "FailureCondition";
        var os = profile.Ios != null ? "iOS" : OperatingSystem.IsWindows() ? "Windows" :
            OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsLinux() ? "Linux" : "Other";
        return JsonSerializer.SerializeToElement(new SharedRun(
            1, runId, attempt.Assignment.Trigger ?? "manual",
            environment.BuildSha256.ToLowerInvariant(), envelope.CommitSha?.ToLowerInvariant(), scenario,
            "1", Digest(profile.Test), Digest(new { environment.DeviceId, environment.Platform, variant = profile.Test.Baseline?.Environment ?? profile.Test.Scenario?.Environment }),
            new Device("device-" + environment.DeviceId.ToString("N"), os),
            new Outcome(runId, status, reason, "Condition", true), new CliExit(runId, status, reason, exit, true),
            "ready", null, envelope.TestType, envelope.UiCases), Settings.Json);
    }

    // Only the existing external-run JSON contract can be submitted. Product output and attachments stay local.
    private sealed record Device(string Id, string Os);
    private sealed record Outcome(string RunId, string Status, string Reason, string Origin, bool PostProcessingComplete);
    private sealed record CliExit(string RunId, string Status, string Reason, int ExitCode, bool PostProcessingComplete);
    private sealed record Report(string Sha256, long Bytes);
    private sealed record SharedRun(int SchemaVersion, string RunId, string Trigger, string BuildId, string? CommitSha,
        string ScenarioId, string DefinitionVersion, string ScenarioSha256, string EnvironmentSha256, Device Device,
        Outcome Result, CliExit Cli, string Connection, Report? Report,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? TestType = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        UiCaseSummary? UiCases = null);

    internal static async Task<JobResult> SubmitCloudRunAsync(RunnerCloudClient client, string directory, JobAttempt attempt,
        VerifiedProduct product, int exit, CancellationToken token, string? testType = null, UiCaseSummary? uiCases = null)
    {
        using var input = File.OpenRead(Path.Combine(directory, "cloud-run.json"));
        if (input.Length > 16384) throw new InvalidDataException("Cloud summary exceeds 16 KiB.");
        var run = JsonSerializer.Deserialize<SharedRun>(input, Settings.Json) ?? throw new InvalidDataException("Missing Cloud summary.");
        if (run.SchemaVersion != 1 || run.RunId != attempt.RunId || run.Cli.RunId != run.RunId ||
            run.Result.RunId != run.RunId || run.Cli.ExitCode != exit || run.Trigger != (attempt.Assignment.Trigger ?? "manual") ||
            !string.Equals(run.CommitSha, product.CommitSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Cloud summary does not match this execution.");
        Settings.Hash(run.EnvironmentSha256, 64); Settings.Hash(run.ScenarioSha256, 64);
        static bool Identifier(string value) => Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z");
        static bool Label(string value) => Regex.IsMatch(value, @"\A[A-Za-z][A-Za-z0-9_]{0,63}\z");
        if (!Identifier(run.BuildId) || !Identifier(run.ScenarioId) || !Identifier(run.DefinitionVersion) ||
            !Label(run.Device.Id.Replace('-', '_')) || !Label(run.Device.Os) || !Label(run.Result.Status) ||
            !Label(run.Result.Reason) || !Label(run.Result.Origin) || !Label(run.Connection) ||
            run.Cli.Status != run.Result.Status || run.Cli.Reason != run.Result.Reason ||
            run.Cli.PostProcessingComplete != run.Result.PostProcessingComplete)
            throw new InvalidDataException("Invalid Cloud summary metadata.");
        if (run.Report != null)
        {
            Settings.Hash(run.Report.Sha256, 64);
            if (run.Report.Bytes <= 0) throw new InvalidDataException("Invalid report size.");
        }
        var kind = testType is "ui" or "visual" ? testType : null;
        if (run.TestType != null && run.TestType != kind) throw new InvalidDataException("Cloud summary test type mismatch.");
        await client.SubmitRunAsync(JsonSerializer.SerializeToElement(run with { TestType = kind, UiCases = uiCases }, Settings.Json), token);
        return new(exit, run.RunId);
    }
}
