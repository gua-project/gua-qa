using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Reporting.Cloud;

namespace Gua.QA.Cli.Analysis;

internal static class AnalysisDelivery
{
    internal sealed record Approval(int SchemaVersion, string RunId, Guid AnalysisId, string Sha256,
        CloudSettings Cloud, bool ApprovedForSharing, bool ReviewedForSecrets);

    internal static async Task<int> ExecuteAsync(string config, string runId, string analysis, string path, bool retry,
        string? key, CancellationToken token)
    {
        try
        {
            var settings = Settings.Read(config);
            var cloud = settings.Cloud ?? throw new InvalidDataException();
            using var client = new RunnerCloudClient(new RunnerEndpoint(cloud.Origin, cloud.Project),
                cloud.RunnerId, RunnerPermissions.SubmitAnalyses);
            await DeliverAsync(settings, runId, Guid.ParseExact(analysis, "D"), client, path, retry, key, token);
            Console.WriteLine("Analysis submitted.");
            return 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return 4; }
        catch (Exception)
        {
            Console.Error.WriteLine("Analysis not submitted. Check approval, Run and media receipts, and Cloud import access. " +
                "Use 'analyze retry' for a pending transfer. The local analysis and Run are unchanged.");
            return 3;
        }
    }

    internal static async Task DeliverAsync(Settings settings, string runId, Guid id, RunnerCloudClient client,
        string path, bool retry, string? key, CancellationToken token)
    {
        Settings.CheckId(runId);
        var cloud = settings.Cloud ?? throw new InvalidDataException();
        var endpoint = new RunnerEndpoint(cloud.Origin, cloud.Project);
        if (client.RegistrationKey != endpoint.RegistrationKey(cloud.RunnerId) || id == Guid.Empty)
            throw new UnauthorizedAccessException();
        var runs = Path.Combine(settings.StateDirectory, "runs");
        path = Path.GetFullPath(path);

        (Approval Approval, string Hash) Read(FileStream file)
        {
            if (file.Length > 16 * 1024) throw new InvalidDataException();
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            var approval = JsonSerializer.Deserialize<Approval>(bytes, Settings.Json);
            if (approval is not { SchemaVersion: 1, ApprovedForSharing: true, ReviewedForSecrets: true } ||
                approval.RunId != runId || approval.AnalysisId != id || approval.Cloud != cloud)
                throw new UnauthorizedAccessException();
            return (approval, AnalysisJob.Digest(bytes));
        }
        FileStream Open()
        {
            PlaytestDelivery.CheckApprovalPath(runs, path);
            return File.OpenRead(path);
        }

        Approval reviewed;
        string hash;
        using (var file = Open()) (reviewed, hash) = Read(file);
        var resultPath = AnalysisJob.ResultPath(settings.StateDirectory, id);
        if (File.GetAttributes(resultPath).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        await using var resultFile = File.OpenRead(resultPath);
        if (resultFile.Length > 16 * 1024 * 1024) throw new InvalidDataException();
        var data = new byte[resultFile.Length];
        await resultFile.ReadExactlyAsync(data, token);
        if (AnalysisJob.Digest(data) != reviewed.Sha256) throw new UnauthorizedAccessException();
        var result = JsonSerializer.Deserialize<AnalysisResult>(data, Settings.Json);
        if (result is not { SchemaVersion: 1, Status: "partial" or "completed", Plan: {} plan, Target: not null } ||
            result.AnalysisId != id || result.RunId != runId || plan.Target.RunId != runId ||
            plan.Baseline?.RunId != result.CompareRunId || plan.Options.Fps is < 1 or > 10 ||
            !data.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(result, AnalysisJob.ResultJson)))
            throw new InvalidDataException();
        var text = System.Text.Encoding.UTF8.GetString(data);
        if (ReviewedAnalysis.ContainsLikelySecret(text) || key != null && text.Contains(key, StringComparison.Ordinal))
            throw new InvalidDataException();

        // Recreate both sides against current verified envelopes, hashes, presentation timestamps and options.
        using var target = await AnalysisSource.OpenAsync(settings.StateDirectory, runId, plan.Options, token);
        using var baseline = result.CompareRunId == null ? null :
            await AnalysisSource.OpenAsync(settings.StateDirectory, result.CompareRunId, plan.Options, token);
        var (current, _) = Planner.Create(target, baseline, plan.Options);
        if (JsonSerializer.Serialize(current, Settings.Json) != JsonSerializer.Serialize(plan, Settings.Json))
            throw new InvalidDataException();

        Task<IAsyncDisposable?> Authorize(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var config = File.OpenRead(settings.ConfigurationPath!);
            FileStream? file = null;
            try
            {
                var now = Settings.Read(config);
                file = Open();
                if (now.StateDirectory != settings.StateDirectory || now.Cloud != cloud || Read(file).Hash != hash)
                    throw new UnauthorizedAccessException();
                return Task.FromResult<IAsyncDisposable?>(new PlaytestDelivery.Lease(config, file));
            }
            catch { file?.Dispose(); config.Dispose(); throw; }
        }

        static AnalysisRange Range(Interval r) => new(r.StartUs, r.EndUs);
        static AnalysisSourceReview Source(SourcePlan source, Coverage coverage) =>
            new(source.RunId, source.EnvelopeSha256 ?? throw new InvalidDataException(),
                [.. source.Media.Select(m => new AnalysisAsset(m.Sha256, m.Bytes, m.Checkpoint, m.Checkpoint == null ? null : m.Role))],
                source.DurationUs, source.Audio, [.. source.Selected.Select(Range)],
                [.. coverage.Unanalyzed.Select(Range)], coverage.UnanalyzedImages);
        static AnalysisEvidence Evidence(SceneSource scene) => new(scene.Asset,
            scene.Range is {} r ? Range(r) : null, scene.Frames.FirstOrDefault()?.Number, scene.Frames.LastOrDefault()?.Number, scene.Audio);
        var o = plan.Options;
        var projection = new ReviewedAnalysis(id, result.Status, plan.Model, plan.Effort,
            new(o.Mode, o.Events, o.BeforeSeconds, o.AfterSeconds, o.Fps, o.Audio),
            Source(plan.Target, result.Target), plan.Baseline == null ? null : Source(plan.Baseline, result.Baseline!),
            [.. result.Scenes.Select(s => new AnalysisScene(s.Target == null ? null : Evidence(s.Target),
                s.Baseline == null ? null : Evidence(s.Baseline),
                s.Observation, s.Motion, s.Sound, s.Inference, s.Difference))]);
        await new RunOutbox(settings.StateDirectory).SendReviewedAnalysisAsync(projection, hash, client, retry, Authorize, token);
    }
}
