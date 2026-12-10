using System.Net;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Gua.Cloud.Client;

namespace Gua.Execution.Cloud;

public sealed record AssignedSource(string Repository, string Ref, string CommitSha);
public sealed record ResolvedBaseline(string Name, string Environment, int Width, int Height,
    string Artifact, string Sha256, string SourceCommitSha);
public sealed record JobAssignment(string JobId, string AttemptId, string ProfileId, string? Trigger = null,
    AssignedSource? Source = null, string? BaselineBranch = null, ResolvedBaseline[]? Baselines = null);
public sealed record JobAttempt(JobAssignment Assignment, string RunId);
public sealed record JobResult(int ExitCode, string? RegisteredRunId = null);

public interface ICloudJobProfile
{
    string Project { get; }
    string Id { get; }
    bool SupportsGitHubSource { get; }
    Func<JobAttempt, CancellationToken, Task<JobResult>>? Prepare(JobAssignment assignment);
}

public sealed class CloudJobWorker
{
    private readonly RunnerCloudClient cloud;
    private readonly Dictionary<string, ICloudJobProfile> profiles;
    private readonly string state;
    private readonly JsonElement advertisement;
    private readonly TimeSpan interval;
    private readonly TimeSpan leaseBudget;

    private sealed record Receipt(JobAssignment Assignment, string RunId, string? Outcome, string? RegisteredRunId);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public CloudJobWorker(RunnerCloudClient cloud, string stateDirectory, IEnumerable<ICloudJobProfile> localProfiles)
        : this(cloud, stateDirectory, localProfiles, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)) { }

    internal CloudJobWorker(RunnerCloudClient cloud, string stateDirectory, IEnumerable<ICloudJobProfile> localProfiles,
        TimeSpan interval, TimeSpan leaseBudget)
    {
        if (!Path.IsPathFullyQualified(stateDirectory)) throw new ArgumentException("Expected an absolute state directory.");
        this.cloud = cloud;
        this.interval = interval;
        this.leaseBudget = leaseBudget;
        state = Path.Combine(stateDirectory, cloud.RegistrationKey);
        profiles = localProfiles.ToDictionary(p => p.Id, StringComparer.Ordinal);
        if (profiles.Count is < 1 or > 32 || profiles.Values.Any(p => !ValidId(p.Id) || p.Project != cloud.Project))
            throw new ArgumentException("Expected 1–32 local profiles bound to the registered project.");
        string[] profileIds = profiles.Keys.Order(StringComparer.Ordinal).ToArray();
        advertisement = profiles.Values.Any(p => p.SupportsGitHubSource)
            ? JsonSerializer.SerializeToElement(new { profileIds, supportsGitHubSource = true })
            : JsonSerializer.SerializeToElement(new { profileIds });
    }

    private static bool ValidId(string? id) => id != null && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,128}\z");

    public static bool ValidBranch(string value) => value.Length is > 0 and <= 255 && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));

    private static bool SameAssignment(JobAssignment first, JobAssignment next) =>
        (first with { Baselines = null }) == (next with { Baselines = null }) &&
        (first.Baselines ?? []).SequenceEqual(next.Baselines ?? []);

    private static bool Transient(HttpRequestException e) =>
        e.StatusCode is null && e.HttpRequestError != HttpRequestError.ConfigurationLimitExceeded ||
        e.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int?)e.StatusCode >= 500;

    public async Task ListenAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { await PollAsync(token); }
            catch (HttpRequestException e) when (Transient(e)) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
    }

    public async Task PollAsync(CancellationToken token)
    {
        Directory.CreateDirectory(state);
        using var owner = new FileStream(Path.Combine(state, "owner.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var claim = await cloud.ClaimAsync(advertisement, token);
        if (claim is null) return;
        JobAssignment assignment;
        try { assignment = claim.Value.Deserialize<JobAssignment>(Json) ?? throw new JsonException(); }
        catch (JsonException)
        {
            static string? Id(JsonElement value, string field) =>
                value.TryGetProperty(field, out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
            var jobId = Id(claim.Value, "jobId");
            var attemptId = Id(claim.Value, "attemptId");
            if (!ValidId(jobId) || !ValidId(attemptId)) throw new InvalidDataException("Invalid assignment identifiers.");
            try
            {
                await cloud.CompleteAsync(jobId!, attemptId!, JsonSerializer.SerializeToElement(new { outcome = "ProfileRejected" }), token);
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict) { }
            return;
        }
        if (!ValidId(assignment.JobId) || !ValidId(assignment.AttemptId) || !ValidId(assignment.ProfileId))
            throw new InvalidDataException("Invalid assignment identifiers.");

        var (job, attempt, profile, _, _, _, _) = assignment;
        try
        {
            // Cloud owns the 30 s lease. Start our shorter deadline before the request.
            using var live = CancellationTokenSource.CreateLinkedTokenSource(token);
            live.CancelAfter(leaseBudget);
            await cloud.HeartbeatAsync(job, attempt, live.Token);
            var path = Path.Combine(state, Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(job))) + ".json");
            string outcome;
            string? registered = null;
            async Task<Receipt?> ReadReceipt(string file) => !File.Exists(file) ? null :
                JsonSerializer.Deserialize<Receipt>(await File.ReadAllBytesAsync(file, live.Token), Json)
                    ?? throw new InvalidDataException("Invalid job receipt.");
            var receipt = await ReadReceipt(path);
            // The first completed visual attempt anchors all subsequent comparisons for this job.
            // Each authorized retry still executes at most once, even after a Runner restart.
            if (receipt?.Outcome?.StartsWith("CliExit", StringComparison.Ordinal) == true &&
                receipt.Assignment.BaselineBranch != null && receipt.Assignment.AttemptId != attempt &&
                SameAssignment(receipt.Assignment with { AttemptId = attempt }, assignment))
            {
                path += "." + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(attempt)));
                receipt = await ReadReceipt(path);
            }
            if (receipt != null)
            {
                bool same = SameAssignment(receipt.Assignment, assignment);
                if (same && receipt.Outcome != null)
                    (outcome, registered) = (receipt.Outcome, receipt.RegisteredRunId);
                else outcome = receipt.Assignment.AttemptId == attempt && !same
                    ? "ProfileRejected" : "AlreadyClaimed";
            }
            else if ((assignment.Baselines != null && assignment.BaselineBranch == null) ||
                (assignment.BaselineBranch != null && !ValidBranch(assignment.BaselineBranch)) ||
                !profiles.TryGetValue(profile, out var local) || local.Prepare(assignment) is not { } execute)
            {
                outcome = "ProfileRejected";
                Save(path, new(assignment, Guid.NewGuid().ToString("N"), outcome, null), false);
            }
            else
            {
                var completed = await ExecuteOnceAsync(path, assignment, execute, live);
                outcome = completed.Outcome!;
                registered = completed.RegisteredRunId;
            }
            live.Token.ThrowIfCancellationRequested();
            var completion = registered == null ? JsonSerializer.SerializeToElement(new { outcome })
                : JsonSerializer.SerializeToElement(new { outcome, runId = registered });
            try { await cloud.CompleteAsync(job, attempt, completion, live.Token); }
            catch (HttpRequestException e) when (registered != null && e.StatusCode == HttpStatusCode.Conflict)
            {
                // 409 also means a live attempt rejected the reported Run correlation.
                // A second heartbeat distinguishes that case from cancellation or reassignment.
                await cloud.HeartbeatAsync(job, attempt, live.Token);
                string failure = outcome == "CliExit0" ? "CliExit12" : outcome;
                Save(path, new(assignment, registered, failure, null), true);
                await cloud.CompleteAsync(job, attempt, JsonSerializer.SerializeToElement(new { outcome = failure }), live.Token);
            }
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict) { }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
    }

    private async Task<Receipt> ExecuteOnceAsync(string path, JobAssignment assignment,
        Func<JobAttempt, CancellationToken, Task<JobResult>> execute, CancellationTokenSource live)
    {
        var receipt = new Receipt(assignment, Guid.NewGuid().ToString("N"), null, null);
        Save(path, receipt, false);
        using var stopRenewal = CancellationTokenSource.CreateLinkedTokenSource(live.Token);
        var renewal = RenewAsync(assignment.JobId, assignment.AttemptId, live, stopRenewal.Token);
        try
        {
            live.Token.ThrowIfCancellationRequested();
            JobResult result;
            try { result = await execute(new(assignment, receipt.RunId), live.Token); }
            catch (Exception) when (!live.IsCancellationRequested) { result = new(1); }
            live.Token.ThrowIfCancellationRequested();
            if (result.ExitCode is < 0 or > 99 || result.RegisteredRunId != null && result.RegisteredRunId != receipt.RunId)
                result = new(1);
            var completed = receipt with
            {
                Outcome = "CliExit" + result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                RegisteredRunId = result.RegisteredRunId
            };
            Save(path, completed, true);
            return completed;
        }
        finally
        {
            await stopRenewal.CancelAsync();
            await renewal;
        }
    }

    private async Task RenewAsync(string job, string attempt, CancellationTokenSource live, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await Task.Delay(interval, stop);
                var sent = Stopwatch.GetTimestamp();
                try { await cloud.HeartbeatAsync(job, attempt, stop); }
                catch (HttpRequestException e) when (Transient(e)) { continue; }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { continue; }
                var remaining = leaseBudget - Stopwatch.GetElapsedTime(sent);
                if (remaining <= TimeSpan.Zero) { await live.CancelAsync(); return; }
                live.CancelAfter(remaining);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch { await live.CancelAsync(); throw; }
    }

    private static void Save(string path, Receipt receipt, bool replace)
    {
        string stage = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, receipt, Json);
                file.Flush(true);
            }
            File.Move(stage, path, replace);
        }
        finally { File.Delete(stage); }
    }
}
