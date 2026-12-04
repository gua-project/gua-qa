using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Execution;
using Gua.Reporting;
using Gua.Execution.Cloud;

namespace Gua.QA.Cli;

internal sealed class ProfileTest(Settings settings, string profileId, Profile profile, RunnerCloudClient? reporter, bool cloudAssignment)
{
    internal async Task<JobResult> ExecuteAsync(JobAttempt attempt, Gua.Execution.ExecutionContext context, CancellationToken token)
    {
        var report = new LocalReport(Path.Combine(settings.StateDirectory, "runs"), attempt.RunId);
        string directory = report.DirectoryPath;
        var startedAt = DateTimeOffset.UtcNow;
        var session = context.Session as ILaunchedProcessSession;
        ArtifactReference? baselineImage = null;
        int exit;
        if (profile.Test.Type == "process")
            exit = await session!.WaitForExitAsync(token);
        else
            (exit, baselineImage) = await RunAdapterAsync(attempt, context, session?.ProcessId, directory, token);
        if (exit is < 0 or > 99) exit = 1;
        IReadOnlyList<ArtifactReference> artifacts;
        if (profile.Test.Assembly != null)
            (exit, artifacts) = await UiTestAssembly.ReadResultAsync(report, exit, token);
        else
            artifacts = await report.ReadAdapterArtifactsAsync(token);
        if (baselineImage != null) artifacts = [.. artifacts, baselineImage];
        var result = new { schemaVersion = 1, runId = attempt.RunId, profileId, testType = profile.Test.Type,
            commitSha = context.Product.CommitSha, sha256 = context.Product.Sha256, exitCode = exit };
        var finishedAt = DateTimeOffset.UtcNow;
        var environment = new ReportEnvironment(profileId, context.DeviceId,
            profile.Ios != null ? "iOS" : System.Runtime.InteropServices.RuntimeInformation.OSDescription, context.Product.Sha256);
        await report.SaveAsync(new(attempt.RunId, profile.Test.Type, environment, context.Product.CommitSha,
            startedAt, finishedAt, exit == 0 ? "passed" : "failed", exit, artifacts,
            cloudAssignment ? attempt.Assignment.JobId : null, cloudAssignment ? attempt.Assignment.AttemptId : null), token);
        string stage = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(output, result, cancellationToken: token);
            File.Move(stage, Path.Combine(directory, "result.json"));
        }
        finally { File.Delete(stage); }
        Console.WriteLine(Path.Combine(directory, "result.json"));
        if (profile.Output == "local")
        {
            await report.SaveTransferAsync(TransferStatus.LocalOnly, token);
            return new(exit);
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

    private async Task<(int Exit, ArtifactReference? Baseline)> RunAdapterAsync(JobAttempt attempt, Gua.Execution.ExecutionContext context, int? pid,
        string directory, CancellationToken token)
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
        var baselineImage = profile.Test.Baseline is {} baseline
            ? new LocalBaselines(settings.StateDirectory, baseline).Prepare(start, directory, attempt.RunId)
            : null;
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
        return (profile.Test.Baseline != null && baselineImage == null && process.ExitCode == 0 ? 1 : process.ExitCode, baselineImage);
    }

    // Only the existing external-run JSON contract can be submitted. Product output and attachments stay local.
    private sealed record Device(string Id, string Os);
    private sealed record Outcome(string RunId, string Status, string Reason, string Origin, bool PostProcessingComplete);
    private sealed record CliExit(string RunId, string Status, string Reason, int ExitCode, bool PostProcessingComplete);
    private sealed record Report(string Sha256, long Bytes);
    private sealed record SharedRun(int SchemaVersion, string RunId, string Trigger, string BuildId, string? CommitSha,
        string ScenarioId, string DefinitionVersion, string ScenarioSha256, string EnvironmentSha256, Device Device,
        Outcome Result, CliExit Cli, string Connection, Report? Report);

    internal static async Task<JobResult> SubmitCloudRunAsync(RunnerCloudClient client, string directory, JobAttempt attempt,
        VerifiedProduct product, int exit, CancellationToken token)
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
        await client.SubmitRunAsync(JsonSerializer.SerializeToElement(run, Settings.Json), token);
        return new(exit, run.RunId);
    }
}
