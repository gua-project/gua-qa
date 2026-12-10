using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Cloud.Client;
using Gua.Reporting;
using Gua.Reporting.Cloud;

namespace Gua.QA.Cli;

// Keep the runner's public projection outside the directory populated by the adapter.
internal sealed class QaRunOutbox(string stateDirectory)
{
    private string Queue => Path.Combine(stateDirectory, "run-outbox");
    private sealed record Entry(string? Registration, bool Frozen, bool Delivered, JsonElement Body);

    internal void Prepare(JsonElement projection, string? registration)
    {
        var id = projection.GetProperty("runId").GetString()!;
        Settings.CheckId(id);
        Directory.CreateDirectory(Queue);
        Save(id, new(registration, false, false, projection), replace: false);
    }

    private void Save(string id, Entry entry, bool replace)
    {
        var temp = Path.Combine(Queue, Path.GetRandomFileName());
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, entry);
                file.Flush(true);
            }
            File.Move(temp, Path.Combine(Queue, id + ".json"), replace);
        }
        finally { File.Delete(temp); }
    }

    internal async Task SendAsync(string id, RunnerCloudClient client, bool retryOnly, CancellationToken token,
        bool retryLiveJob = false)
    {
        Settings.CheckId(id);
        string path = Path.Combine(Queue, id + ".json");
        if (!File.Exists(path)) throw new InvalidDataException("No prepared QA Run for this ID.");
        using var owner = new FileStream(Path.Combine(Queue, id + ".lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var entry = JsonSerializer.Deserialize<Entry>(await File.ReadAllBytesAsync(path, token))
            ?? throw new InvalidDataException("Invalid QA Run snapshot.");
        if (entry.Body.GetProperty("runId").GetString() != id || entry.Registration != null && entry.Registration != client.RegistrationKey)
            throw new InvalidDataException("QA Run belongs to a different run or runner registration.");
        if (retryOnly && entry.Registration == null) throw new InvalidDataException("Use runs send to publish a local Run first.");
        var report = new LocalReport(Path.Combine(stateDirectory, "runs"), id);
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
                    Save(id, entry, true);
                }
                await report.SaveTransferAsync(TransferStatus.Pending, token);
                for (int attempt = 1; ; attempt++)
                {
                    try { await client.SubmitRunAsync(entry.Body, token); break; }
                    catch (Exception e) when (retryLiveJob && attempt < 3 && !token.IsCancellationRequested && Transient(e))
                    { await Task.Delay(TimeSpan.FromSeconds(attempt), token); }
                }
                Save(id, entry with { Delivered = true }, true);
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
