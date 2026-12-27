using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Gua.Reporting;

public sealed record PlaytestSnapshot(ReportEnvelope Envelope, PlaytestIdentity? Identity,
    PlaytestEvidence? Evidence, PlaytestProgress? Progress);

public sealed record PlaytestDisplay(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null);
public sealed record PlaytestObservation(string Name, long RunUs);
public sealed record PlaytestReach(long RunUs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SyncKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlaytestObservation? Action = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlaytestObservation? State = null);
public sealed record PlaytestCheckpoint(string Id, int Order, string Status, bool? InitiallySatisfied, long? FirstRunUs,
    long? LastRunUs, int ReachCount, IReadOnlyList<PlaytestReach> Reaches,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HistoryOmitted = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null);
public sealed record PlaytestProgress(int SchemaVersion, string RunId, string ScenarioId, string DefinitionVersion,
    string ScenarioSha256, bool ApprovedForSharing, bool ReviewedForSecrets, IReadOnlyList<PlaytestCheckpoint> Checkpoints,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StartedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Planner = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlaytestDisplay? Scenario = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlaytestDisplay? Goal = null)
{
    public void RequireSharingApproval()
    {
        if (!ApprovedForSharing || !ReviewedForSecrets)
            throw new InvalidDataException("Playtest progress was not approved for sharing.");
    }
}

public sealed partial class LocalReport
{
    // Playtest selects the public projection. No conditions or private state are evaluated here.
    public async Task ValidatePlaytestProgressAsync(JsonElement progress, CancellationToken token = default)
    {
        var snapshot = await ReadPlaytestSnapshotAsync(progress, token);
        snapshot.Progress!.RequireSharingApproval();
    }

    // The optional projection is supplied by Playtest. Reading locally grants no sharing permission.
    public async Task<PlaytestSnapshot> ReadPlaytestSnapshotAsync(JsonElement? progress = null,
        CancellationToken token = default) =>
        await VerifyPlaytestAsync(await ReadEnvelopeAsync(token), token, readIdentity: true, progress: progress);

    // Compare the saved bytes to the import receipt first. A caller may serialize
    // the same projection with a different object key order or escaping.
    private async Task MatchPinnedProgressAsync(JsonElement progress, string expected, CancellationToken token)
    {
        using var input = OpenArtifact("playtest-progress.json");
        if (!Digest(expected) || input.Length is <= 0 or > 256 * 1024)
            throw new InvalidDataException("Invalid pinned Playtest progress.");
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, token);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != expected)
            throw new InvalidDataException("Saved Playtest progress changed.");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (!JsonElement.DeepEquals(document.RootElement, progress))
            throw new InvalidDataException("Playtest progress differs from the reviewed projection.");
    }

    private static PlaytestProgress ParseProgress(JsonElement progress, PlaytestIdentity identity)
    {
        static void Require(bool valid)
        {
            if (!valid) throw new InvalidDataException("Invalid PlaytestProgressV1 snapshot.");
        }
        static bool Text(string? value, int max, bool multiline = false) => value == null ||
            value.Length <= max && value.Any(c => !char.IsWhiteSpace(c) && c != '\uFEFF') &&
            !Regex.IsMatch(multiline ? value.Replace("\n", "") : value, @"[\p{Cc}\u2028\u2029\u202a-\u202e\u2066-\u2069]");
        static bool Time(long? time) => time is >= 0 and <= 86_400_000_000;
        static void CheckFields(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) CheckFields(item);
            if (element.ValueKind != JsonValueKind.Object) return;
            foreach (var field in element.EnumerateObject())
            {
                if (field.Value.ValueKind == JsonValueKind.Null)
                    Require(field.Name is "initiallySatisfied" or "firstRunUs" or "lastRunUs");
                if (field.Name == "historyOmitted") Require(field.Value.ValueKind == JsonValueKind.True);
                CheckFields(field.Value);
            }
        }
        CheckFields(progress);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(progress, new JsonSerializerOptions
            { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Require(bytes.Length <= 128 * 1024);
        var p = JsonSerializer.Deserialize<PlaytestProgress>(bytes, EvidenceJson) ?? throw new InvalidDataException();
        Require(p.SchemaVersion == 1 && PublicId(p.RunId) && p.RunId == identity.RunId &&
            PublicId(p.ScenarioId) && PublicId(p.DefinitionVersion) && Digest(p.ScenarioSha256) &&
            p.Checkpoints.Count <= 128 && p.Mode is null or "Explore" or "Replay" &&
            (p.Planner == null || PublicId(p.Planner)) &&
            (p.StartedAt == null || DateTimeOffset.TryParseExact(p.StartedAt, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _)));
        foreach (var display in new[] { p.Scenario, p.Goal })
            Require(Text(display?.Name, 128) && Text(display?.Description, 1000, true));
        Require(identity.ScenarioId == p.ScenarioId && identity.DefinitionVersion == p.DefinitionVersion &&
            identity.ScenarioSha256 == p.ScenarioSha256);

        int order = 0;
        var ids = new HashSet<string>();
        var keys = new HashSet<string>();
        foreach (var point in p.Checkpoints)
        {
            if (point == null) throw new InvalidDataException("Missing checkpoint.");
            Require(PublicId(point.Id) && ids.Add(point.Id) && point.Order > order && point.Order <= 128 &&
                Text(point.Name, 128) && Text(point.Description, 1000, true));
            order = point.Order;
            var count = point.ReachCount;
            Require(count is >= 0 and <= 1_000_000 && point.Reaches.Count <= 128 &&
                (point.HistoryOmitted ? point.Reaches.Count < count : point.Reaches.Count == count));
            Require(point.Status switch
            {
                "initial" => point.InitiallySatisfied == true && count > 0,
                "achieved" => point.InitiallySatisfied == false && count > 0,
                "missed" => point.InitiallySatisfied == false && count == 0,
                "not_evaluated" => point.InitiallySatisfied == null && count == 0,
                "indeterminate" => point.InitiallySatisfied != true && count == 0,
                _ => false
            });
            var first = point.FirstRunUs;
            var last = point.LastRunUs;
            if (first == null || last == null)
            {
                Require(first == last && point.Reaches.Count == 0);
                continue;
            }
            Require(count > 0 && Time(first) && Time(last) && (count == 1 ? first == last : last - first >= count - 1));
            long previous = -1;
            foreach (var reach in point.Reaches)
            {
                if (reach == null) throw new InvalidDataException("Missing occurrence.");
                Require(Time(reach.RunUs) && (previous < 0 ? reach.RunUs == first : reach.RunUs > previous) &&
                    (reach.SyncKey == null || PublicId(reach.SyncKey) && keys.Add(reach.SyncKey)));
                foreach (var reference in new[] { reach.Action, reach.State })
                    Require(reference == null || PublicId(reference.Name) && Time(reference.RunUs) && reference.RunUs <= reach.RunUs);
                previous = reach.RunUs;
            }
            if (previous >= 0) Require(point.HistoryOmitted ? last - previous >= count - point.Reaches.Count : previous == last);
        }
        return p;
    }
}
