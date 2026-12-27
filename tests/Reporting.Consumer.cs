#nullable enable
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Cloud.Client;
using Gua.Reporting;
using Gua.Reporting.Cloud;

var state = Directory.CreateTempSubdirectory();
try
{
    var id = Guid.NewGuid().ToString("N");
    var report = new LocalReport(Path.Combine(state.FullName, "runs"), id);
    var identity = new { scenarioId = "demo", definitionVersion = "v1", scenarioSha256 = new string('b', 64),
        buildId = "build", environmentSha256 = new string('c', 64) };
    var result = new { runId = id, status = "Passed", reason = "GoalSatisfied", origin = "Condition", postProcessingComplete = true };
    var manifest = new List<ArtifactReference>();
    foreach (var name in new[] { "run", "primary", "completion", "result" })
    {
        var path = name + ".json";
        var bytes = name == "result" ? JsonSerializer.SerializeToUtf8Bytes(result) :
            JsonSerializer.SerializeToUtf8Bytes(new { runId = id, name, identity = name == "run" ? identity : null });
        File.WriteAllBytes(Path.Combine(report.DirectoryPath, path), bytes);
        manifest.Add(new(id, "playtest-" + name, path, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes))));
    }
    File.WriteAllBytes(Path.Combine(report.DirectoryPath, "artifacts.json"),
        JsonSerializer.SerializeToUtf8Bytes(manifest, JsonSerializerOptions.Web));
    var resultPath = Path.Combine(report.DirectoryPath, "result.json");
    var original = File.ReadAllBytes(resultPath);
    await report.SavePlaytestAsync(new(id, "playtest", new("sample", Guid.NewGuid(), "Linux", new string('a', 64)),
        null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "passed", 0, []));
    await report.SaveTransferAsync(TransferStatus.LocalOnly);

    using var client = new RunnerCloudClient(new("https://cloud.invalid", "demo"), "fixture",
        RunnerPermissions.SubmitRuns, new NoCredentials());
    var registration = client.RegistrationKey;
    var summary = JsonSerializer.SerializeToElement(new { schemaVersion = 1, runId = id, identity.scenarioId,
        identity.definitionVersion, identity.scenarioSha256, identity.buildId, identity.environmentSha256, commitSha = (string?)null,
        trigger = "manual", device = new { id = "sample", os = "Linux" }, connection = "ready", report = (object?)null,
        result, cli = new { runId = id, result.status, result.reason, result.postProcessingComplete, exitCode = 0 } });
#if REPORTING_WITH_PROGRESS
    if (await report.ReadPlaytestEvidenceAsync() != null) throw new InvalidDataException("Unexpected media.");
    var progress = new PlaytestProgress(1, id, identity.scenarioId, identity.definitionVersion, identity.scenarioSha256, true, true,
        [new("start", 1, "initial", true, 0, 0, 1, [new(0)], Name: "開始")]);
    var snapshot = await report.ReadPlaytestSnapshotAsync(JsonSerializer.SerializeToElement(progress, JsonSerializerOptions.Web));
    if (snapshot.Identity?.RunId != id || snapshot.Progress?.Checkpoints.Single().Name != "開始")
        throw new InvalidDataException("Lost Run identity or checkpoint.");
    var extended = JsonObject.Create(summary)!;
    extended["playtestProgress"] = JsonSerializer.SerializeToNode(snapshot.Progress, JsonSerializerOptions.Web);
    summary = JsonSerializer.SerializeToElement(extended);
    await new RunOutbox(state.FullName).PreparePlaytestSummaryAsync(summary, registration, "policy-1");
    await new RunOutbox(state.FullName).PreparePlaytestDeliveryAsync(summary, registration, "policy-1", [], retry: true);
#else
    new RunOutbox(state.FullName).PrepareSummary(summary, registration, "policy-1");
#endif

    // Exercise the public retry API offline. Consent has been withdrawn since enqueueing.
    var reopened = new RunOutbox(state.FullName);
    var pending = reopened.PendingSummaryIds(registration).Single();
    if (pending != id || reopened.PendingSummaryIds("other").Any())
        throw new InvalidDataException("Unexpected Run or registration.");
    var checkedConsent = false;
    try
    {
        await reopened.SendSummaryAsync(pending, client, (body, policy, _) =>
        {
            if (policy != "policy-1" || !JsonElement.DeepEquals(body, summary))
                throw new InvalidDataException("Queued summary or policy changed.");
            checkedConsent = true;
            return Task.FromResult<IAsyncDisposable?>(null);
        });
        throw new InvalidDataException("Delivery without consent.");
    }
    catch (UnauthorizedAccessException) when (checkedConsent) { }
    using var transfer = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(report.DirectoryPath, "transfer.json")));
    if (transfer.RootElement.GetProperty("runId").GetString() != id ||
        transfer.RootElement.GetProperty("status").GetString() != "Failed" ||
        new RunOutbox(state.FullName).PendingSummaryIds(registration).Single() != id ||
        !original.SequenceEqual(File.ReadAllBytes(resultPath)))
        throw new InvalidDataException("Revoking consent must preserve the pending Run and its result.");
    Console.WriteLine("Reporting consumer passed.");
}
finally { state.Delete(true); }

sealed class NoCredentials : IRunnerCredentialSource
{
    public byte[] Read(RunnerEndpoint endpoint) => throw new InvalidOperationException("Unexpected token exchange.");
}
