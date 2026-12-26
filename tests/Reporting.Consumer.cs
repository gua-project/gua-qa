#nullable enable
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Reporting;
using Gua.Reporting.Cloud;

var state = Directory.CreateTempSubdirectory();
try
{
    var id = Guid.NewGuid().ToString("N");
    var report = new LocalReport(Path.Combine(state.FullName, "runs"), id);
    var manifest = new List<ArtifactReference>();
    foreach (var name in new[] { "run", "primary", "completion", "result" })
    {
        var path = name + ".json";
        var identity = new { scenarioId = "demo", definitionVersion = "v1", scenarioSha256 = new string('b', 64),
            buildId = "build", environmentSha256 = new string('c', 64) };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { runId = id, name, identity = name == "run" ? identity : null });
        File.WriteAllBytes(Path.Combine(report.DirectoryPath, path), bytes);
        manifest.Add(new(id, "playtest-" + name, path, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes))));
    }
    File.WriteAllBytes(Path.Combine(report.DirectoryPath, "artifacts.json"),
        JsonSerializer.SerializeToUtf8Bytes(manifest, JsonSerializerOptions.Web));
    await report.SavePlaytestAsync(new(id, "playtest", new("sample", Guid.NewGuid(), "Linux", new string('a', 64)),
        null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "passed", 0, []));
    await report.SaveTransferAsync(TransferStatus.LocalOnly);
    var summary = JsonSerializer.SerializeToElement(new { schemaVersion = 1, runId = id });
#if REPORTING_1_0_1
    new RunOutbox(state.FullName).PrepareSummary(summary, "fixture", "policy-1");
#else
    if (await report.ReadPlaytestEvidenceAsync() != null) throw new InvalidDataException("Unexpected media.");
    var progress = new PlaytestProgress(1, id, "demo", "v1", new string('b', 64), true, true,
        [new("start", 1, "initial", true, 0, 0, 1, [new(0)], Name: "開始")]);
    var snapshot = await report.ReadPlaytestSnapshotAsync(JsonSerializer.SerializeToElement(progress, JsonSerializerOptions.Web));
    if (snapshot.Progress?.Checkpoints.Single().Name != "開始") throw new InvalidDataException("Lost checkpoint.");
    var run = snapshot.Identity!;
    var result = new { runId = id, status = "Passed", reason = "GoalSatisfied", origin = "Condition", postProcessingComplete = true };
    summary = JsonSerializer.SerializeToElement(new { schemaVersion = 1, run.RunId, run.ScenarioId, run.DefinitionVersion,
        run.ScenarioSha256, run.BuildId, run.EnvironmentSha256, commitSha = (string?)null, playtestProgress = progress,
        trigger = "manual", device = new { id = "sample", os = "Linux" }, connection = "ready", report = (object?)null,
        result, cli = new { runId = id, result.status, result.reason, result.postProcessingComplete, exitCode = 0 } },
        JsonSerializerOptions.Web);
    await new RunOutbox(state.FullName).PreparePlaytestSummaryAsync(summary, "fixture", "policy-1");
    await new RunOutbox(state.FullName).PreparePlaytestDeliveryAsync(summary, "fixture", "policy-1", [], retry: true);
#endif
    if (new RunOutbox(state.FullName).PendingSummaryIds("fixture").Single() != id)
        throw new InvalidDataException("Lost queued summary.");
    Console.WriteLine("Reporting consumer passed.");
}
finally { state.Delete(true); }
