using Gua.Reporting.Cloud;
using System.Diagnostics;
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
            (exit, artifacts, uiCases) = await UiTestAssembly.ReadResultAsync(report, exit, token, context.Product.Sources);
        else
        {
            artifacts = await report.ReadAdapterArtifactsAsync(token);
            if (profile.Test.Type == "ui" && artifacts.Where(a => a.Kind == "ui-test-results").Take(2).ToArray() is [var trx])
            {
                using var input = report.OpenArtifact(trx.Path);
                uiCases = TrxCaseSummary.Read(input, token, context.Product.Sources);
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
        var playtest = profile.Test.Type == "playtest" && artifacts.Any(a =>
            a.Kind is "playtest-run" or "playtest-primary" or "playtest-completion" or "playtest-result" or
            PlaytestEvidence.VideoKind or PlaytestEvidence.TimelineKind or PlaytestEvidence.ActionsKind or PlaytestEvidence.StatesKind);
        if (playtest)
        {
            // The adapter exit includes post-processing (e.g. exit 11 with a Passed primary verdict).
            // Preserve Playtest's own status independently of that exit and of any Cloud transfer.
            if (artifacts.Where(a => a.Kind == "playtest-result").ToArray() is [var reference])
            {
                using var document = JsonDocument.Parse(await report.ReadVerifiedAsync(reference, 16 * 1024 * 1024, token),
                    new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (document.RootElement.TryGetProperty("status", out var status))
                {
                    var verdict = status.ValueKind == JsonValueKind.String ? status.GetString() : null;
                    if (verdict is not ("Passed" or "Failed" or "Invalid" or "TimedOut" or "Aborted" or "Unverified"))
                        throw new InvalidDataException("Invalid Playtest result status.");
                    envelope = envelope with { Status = verdict.ToLowerInvariant() };
                }
            }
            await report.SavePlaytestAsync(envelope with { Artifacts = [] }, token);
        }
        else
        {
            await report.SaveAsync(envelope, token);
            string stage = Path.Combine(directory, Path.GetRandomFileName());
            try
            {
                await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(output, result, cancellationToken: token);
                File.Move(stage, Path.Combine(directory, "result.json"));
            }
            finally { File.Delete(stage); }
        }
        if (checkpoints != null)
            foreach (var point in checkpoints)
                Console.WriteLine($"{point.Id}: {point.Status} ({point.Component?.Failure ?? point.Reason})");
        if (checkpoints?.Any(point => point.Component != null) == true)
        {
            try { Console.WriteLine(await VisualReview.WriteAsync(directory, envelope, token)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // An optional index must never replace the verdict or block the Run outbox.
                Console.Error.WriteLine("Could not create visual-review.html. See envelope.json for the verified image paths.");
            }
        }
        Console.WriteLine(Path.Combine(directory, "result.json"));
        var qa = profile.Test.Type is "ui" or "visual";
        var outbox = new RunOutbox(settings.StateDirectory);
        if (qa && (profile.Output == "cloud" || !cloudAssignment))
            outbox.PrepareQa(QaRunV2(envelope), profile.Output == "cloud" ? reporter!.RegistrationKey : null);
        if (profile.Output == "local")
        {
            await report.SaveTransferAsync(TransferStatus.LocalOnly, token);
            return new(exit);
        }

        if (qa || playtest)
        {
            bool queued = qa;
            try
            {
                if (playtest)
                {
                    using var source = report.OpenArtifact("cloud-run.json");
                    var summary = ReadSummary(source, attempt, context.Product, exit, includeReport: false);
                    if (profile.DeclarePlaytestRecording && (await report.ReadPlaytestEvidenceAsync(token))?.Timeline is {} timeline)
                    {
                        var body = System.Text.Json.Nodes.JsonObject.Create(summary)!;
                        body["recording"] = JsonSerializer.SerializeToNode(new { status = "pending", videoSha256 = timeline.Video.Sha256 });
                        summary = JsonSerializer.SerializeToElement(body);
                    }
                    await outbox.PreparePlaytestSummaryAsync(summary, reporter!.RegistrationKey, profileId, token);
                    queued = true;
                    await PlaytestDelivery.SendSummaryAsync(settings, attempt.RunId, reporter, token);
                }
                else await outbox.SendQaAsync(attempt.RunId, reporter!, false, token, retryLiveJob: cloudAssignment);
                return new(exit, attempt.RunId);
            }
            catch (Exception e) when (!token.IsCancellationRequested && e is (HttpRequestException or IOException or
                InvalidDataException or UnauthorizedAccessException or OperationCanceledException or NotSupportedException or JsonException or
                System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException))
            {
                if (!queued)
                {
                    await report.SaveTransferAsync(TransferStatus.Failed, CancellationToken.None);
                    Console.Error.WriteLine($"Playtest summary was not queued for Run {attempt.RunId}. Check cloud-run.json and its Run identity.");
                }
                else Console.Error.WriteLine($"Cloud transfer failed for Run {attempt.RunId}. Retry with 'gua-qa runs retry --config <file> --run {attempt.RunId}'.");
                return new(exit);
            }
        }
        await report.SaveTransferAsync(TransferStatus.Pending, token);
        JobResult submitted;
        try { submitted = await SubmitCloudRunAsync(reporter!, directory, attempt, context.Product, exit, token); }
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
        async Task<ArtifactReference?> Prepare(string id, VisualBaseline spec)
        {
            var supply = await BaselineSupply.ResolveAsync(settings, spec, attempt, baselineReader, start, directory, token);
            supplies.Add(id, supply);
            return supply.Image;
        }
        var baselineImage = profile.Test.Baseline is {} baseline
            ? await Prepare(baseline.Name, baseline)
            : null;
        if (baselineImage != null) baselines.Add(baselineImage);
        start.Environment.Remove("GUA_QA_VISUAL_PLAN");
        if (profile.Test.Scenario is {} scenario)
        {
            var plan = new List<object>();
            foreach (var point in scenario.Checkpoints)
            {
                var image = await Prepare(point.Id, scenario.Baseline(point));
                if (image != null) baselines.Add(image);
                var name = start.Environment["GUA_QA_BASELINE_NAME"];
                var variant = start.Environment["GUA_QA_BASELINE_VARIANT"];
                plan.Add(point.Target == null
                    ? new { point.Id, name, variant, sha256 = image?.Sha256 }
                    : new { point.Id, name, variant, sha256 = image?.Sha256, point.Target, scenario.Viewport,
                        frameWidth = scenario.Width, frameHeight = scenario.Height });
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

    internal static JsonElement QaRunV2(ReportEnvelope envelope)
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
            envelope.UiCases,
            visualCheckpoints = envelope.VisualCheckpoints?.Select(p => new { p.Id, p.Status, p.Reason, p.DifferentPixels,
                p.BaselineSha256, p.BaselineBranch, baselineSourceCommit = p.BaselineSourceCommitSha, p.Component }) }, QaRunJson)!;
        body["postProcessingComplete"] = null;
        return JsonSerializer.SerializeToElement(body);
    }

    private static readonly JsonSerializerOptions QaRunJson = new(Settings.Json)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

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
        VerifiedProduct product, int exit, CancellationToken token)
    {
        using var input = File.OpenRead(Path.Combine(directory, "cloud-run.json"));
        await client.SubmitRunAsync(ReadSummary(input, attempt, product, exit), token);
        return new(exit, attempt.RunId);
    }

    private static JsonElement ReadSummary(FileStream input, JobAttempt attempt, VerifiedProduct product, int exit,
        bool includeReport = true)
    {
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
        if (run.TestType != null) throw new InvalidDataException("Cloud summary test type mismatch.");
        return JsonSerializer.SerializeToElement(run with { UiCases = null, Report = includeReport ? run.Report : null }, Settings.Json);
    }
}
