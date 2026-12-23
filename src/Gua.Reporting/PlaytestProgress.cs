using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gua.Reporting;

public sealed partial class LocalReport
{
    private sealed record Display(string? Name = null, string? Description = null);
    private sealed record Observation(string Name, long RunUs);
    private sealed record Reach(long RunUs, string? SyncKey = null, Observation? Action = null, Observation? State = null);
    private sealed record Point(string Id, int Order, string Status, bool? InitiallySatisfied, long? FirstRunUs,
        long? LastRunUs, int ReachCount, Reach[] Reaches, bool HistoryOmitted = false,
        string? Name = null, string? Description = null);
    private sealed record Progress(int SchemaVersion, string RunId, string ScenarioId, string DefinitionVersion,
        string ScenarioSha256, bool ApprovedForSharing, bool ReviewedForSecrets, Point[] Checkpoints,
        string? StartedAt = null, string? Mode = null, string? Planner = null, Display? Scenario = null, Display? Goal = null);

    // Playtest selects the public projection. No conditions or private state are evaluated here.
    public async Task ValidatePlaytestProgressAsync(JsonElement progress, CancellationToken token = default)
    {
        static void Require(bool valid)
        {
            if (!valid) throw new InvalidDataException("Invalid PlaytestProgressV1 snapshot.");
        }
        static bool Text(string? value, int max, bool multiline = false) => value == null ||
            value.Length <= max && !string.IsNullOrWhiteSpace(value) &&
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
        var p = JsonSerializer.Deserialize<Progress>(bytes, EvidenceJson) ?? throw new InvalidDataException();
        Require(p.SchemaVersion == 1 && p.RunId == RunId && p.ApprovedForSharing && p.ReviewedForSecrets &&
            PublicId(p.ScenarioId) && PublicId(p.DefinitionVersion) && Digest(p.ScenarioSha256) &&
            p.Checkpoints.Length <= 128 && p.Mode is null or "Explore" or "Replay" &&
            (p.Planner == null || PublicId(p.Planner)) &&
            (p.StartedAt == null || DateTimeOffset.TryParseExact(p.StartedAt, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _)));
        foreach (var display in new[] { p.Scenario, p.Goal })
            Require(Text(display?.Name, 128) && Text(display?.Description, 1000, true));
        var envelope = await ReadEnvelopeAsync(token);
        await VerifyPlaytestAsync(envelope, token);
        using var file = OpenArtifact("run.json");
        var header = await JsonSerializer.DeserializeAsync<DocumentHeader>(file, Json, token);
        Require(header?.Identity is {} id && id.ScenarioId == p.ScenarioId &&
            id.DefinitionVersion == p.DefinitionVersion && id.ScenarioSha256 == p.ScenarioSha256);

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
            Require(count is >= 0 and <= 1_000_000 && point.Reaches.Length <= 128 &&
                (point.HistoryOmitted ? point.Reaches.Length < count : point.Reaches.Length == count));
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
                Require(first == last && point.Reaches.Length == 0);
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
            if (previous >= 0) Require(point.HistoryOmitted ? last - previous >= count - point.Reaches.Length : previous == last);
        }
    }
}
