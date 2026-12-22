using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gua.Cloud.Client;

namespace Gua.Reporting.Cloud;

// Keep the runner's public projection outside the directory populated by the adapter.
public sealed partial class RunOutbox(string stateDirectory, string? runsDirectory = null)
{
    private string QaQueue => Path.Combine(stateDirectory, "run-outbox");
    private string SummaryQueue => Path.Combine(stateDirectory, "summary-outbox");
    private static readonly JsonSerializerOptions Strict = new() { AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true };
    private sealed record Entry(string? Registration, bool Frozen, bool Delivered, JsonElement Body, string? PolicyKey = null,
        string? SummaryHash = null);

    private static string SummaryHash(JsonElement body, string? registration, string? policyKey) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { body, registration, policyKey })));

    private static void CheckId(string id)
    {
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,128}\z")) throw new InvalidDataException("Invalid identifier.");
    }

    public void PrepareQa(JsonElement projection, string? registration)
    {
        if (projection.GetProperty("schemaVersion").GetInt32() != 2) throw new InvalidDataException("Expected QA v2.");
        Prepare(QaQueue, new(registration, false, false, projection));
    }

    // The caller owns the summary schema, consent and policy identity. Never add attachment receipts here.
    public void PrepareSummary(JsonElement summary, string registration, string policyKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registration);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyKey);
        Prepare(SummaryQueue, new(registration, true, false, summary, policyKey, SummaryHash(summary, registration, policyKey)));
    }

    public IEnumerable<string> PendingSummaryIds(string registration)
    {
        if (!Directory.Exists(SummaryQueue)) yield break;
        foreach (var path in Directory.EnumerateFiles(SummaryQueue, "*.json"))
        {
            Entry? entry;
            using (var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                entry = JsonSerializer.Deserialize<Entry>(input, Strict);
            if (entry is { Delivered: false } && entry.Registration == registration)
                yield return Path.GetFileNameWithoutExtension(path);
        }
    }

    internal JsonElement PreparedRun(string id, string registration, bool summary, bool requireDelivery = true)
    {
        CheckId(id);
        var path = Path.Combine(summary ? SummaryQueue : QaQueue, id + ".json");
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var entry = JsonSerializer.Deserialize<Entry>(file, Strict);
        if (entry is not { Frozen: true } || requireDelivery && !entry.Delivered || entry.Registration != registration ||
            entry.Body.GetProperty("runId").GetString() != id ||
            summary && (string.IsNullOrWhiteSpace(entry.PolicyKey) ||
                entry.SummaryHash != SummaryHash(entry.Body, entry.Registration, entry.PolicyKey)))
            throw new InvalidDataException("Submit the Run to this registration before sharing evidence.");
        return entry.Body;
    }

    private static void Prepare(string queue, Entry entry)
    {
        var id = entry.Body.GetProperty("runId").GetString() ?? throw new InvalidDataException("Missing run ID.");
        CheckId(id);
        Directory.CreateDirectory(queue);
        Save(queue, id, entry, replace: false);
    }

    private static void Save<T>(string queue, string id, T entry, bool replace)
    {
        var temp = Path.Combine(queue, Path.GetRandomFileName());
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, entry);
                file.Flush(true);
            }
            File.Move(temp, Path.Combine(queue, id + ".json"), replace);
        }
        finally { File.Delete(temp); }
    }

    public Task SendQaAsync(string id, RunnerCloudClient client, bool retryOnly, CancellationToken token,
        bool retryLiveJob = false) =>
        DeliverAsync(QaQueue, id, client, retryOnly, token, retryLiveJob, null);

    // Hold the caller's policy lease across token exchange and POST. A null lease denies delivery.
    public Task SendSummaryAsync(string id, RunnerCloudClient client,
        Func<JsonElement, string, CancellationToken, Task<IAsyncDisposable?>> authorize,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(authorize);
        return DeliverAsync(SummaryQueue, id, client, true, token, false, authorize);
    }

    private async Task DeliverAsync(string queue, string id, RunnerCloudClient client, bool retryOnly,
        CancellationToken token, bool retryLiveJob, Func<JsonElement, string, CancellationToken, Task<IAsyncDisposable?>>? authorize)
    {
        CheckId(id);
        string path = Path.Combine(queue, id + ".json");
        if (!File.Exists(path)) throw new InvalidDataException("No prepared QA Run for this ID.");
        using var owner = new FileStream(Path.Combine(queue, id + ".lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var entry = JsonSerializer.Deserialize<Entry>(await File.ReadAllBytesAsync(path, token), Strict)
            ?? throw new InvalidDataException("Invalid QA Run snapshot.");
        if (entry.Body.GetProperty("runId").GetString() != id || entry.Registration != null && entry.Registration != client.RegistrationKey)
            throw new InvalidDataException("QA Run belongs to a different run or runner registration.");
        if (retryOnly && entry.Registration == null) throw new InvalidDataException("Use runs send to publish a local Run first.");
        if (authorize != null && (!entry.Frozen || string.IsNullOrWhiteSpace(entry.PolicyKey) ||
            entry.SummaryHash != SummaryHash(entry.Body, entry.Registration, entry.PolicyKey)) ||
            authorize == null && (entry.PolicyKey != null || entry.SummaryHash != null))
            throw new InvalidDataException("Invalid Run policy.");
        var report = new LocalReport(runsDirectory ?? Path.Combine(stateDirectory, "runs"), id);
        if (!entry.Delivered)
        {
            try
            {
                if (!entry.Frozen)
                {
                    var body = JsonObject.Create(entry.Body)!;
                    var artifacts = new ArtifactOutbox(stateDirectory, client).CompletedIds(id);
                    body["artifacts"] = JsonSerializer.SerializeToNode(artifacts);
                    entry = new(client.RegistrationKey, true, false, JsonSerializer.SerializeToElement(body));
                    Save(queue, id, entry, true);
                }
                await report.SaveTransferAsync(TransferStatus.Pending, token);
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        await using var lease = authorize == null ? null :
                            await authorize(entry.Body, entry.PolicyKey!, token) ??
                            throw new UnauthorizedAccessException("Run delivery was not approved.");
                        await client.SubmitRunAsync(entry.Body, token);
                        Save(queue, id, entry with { Delivered = true }, true);
                        break;
                    }
                    catch (Exception e) when (retryLiveJob && attempt < 3 && !token.IsCancellationRequested && Transient(e))
                    { await Task.Delay(TimeSpan.FromSeconds(attempt), token); }
                }
            }
            catch
            {
                await report.SaveTransferAsync(TransferStatus.Failed, CancellationToken.None);
                throw;
            }
        }
        await report.SaveTransferAsync(TransferStatus.Submitted, CancellationToken.None);
    }

    private static bool Transient(Exception e) => e is OperationCanceledException ||
        e is HttpRequestException h && (h.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
            (int)h.StatusCode >= 500);
}
