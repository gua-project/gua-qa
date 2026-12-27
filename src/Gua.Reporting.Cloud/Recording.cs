using System.Globalization;
using System.Text.Json;

namespace Gua.Reporting.Cloud;

public sealed partial class RunOutbox
{
    private const long MaxTime = 86_400_000_000;
    private sealed record RecordingAsset(Guid Id, string Sha256, long Bytes);

    private static void CheckRecording(JsonElement summary, PlaytestEvidence? evidence, bool required)
    {
        if (!summary.TryGetProperty("recording", out var declaration))
        {
            if (!required) return;
        }
        else if (declaration.ValueKind == JsonValueKind.Object && declaration.TryGetProperty("status", out var status))
        {
            var count = declaration.EnumerateObject().Count();
            if (!required && count == 1 && status.GetString() is "none" or "withheld" or "missing") return;
            if (count == 2 && status.GetString() == "pending" && evidence?.Timeline is {} index &&
                declaration.TryGetProperty("videoSha256", out var hash) && hash.GetString() == index.Video.Sha256)
                return;
        }
        throw new InvalidDataException("Expected the approved recording declaration in the frozen Run.");
    }

    // Cloud compares JSON.stringify(parsed) byte for byte. Normalize the spelling
    // of finite state numbers, including -0 and the decimal/exponent boundary.
    private static JsonElement StateValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number) return value;
        var n = value.GetDouble();
        var text = n == 0 ? "0" : n.ToString("R", CultureInfo.InvariantCulture);
        if (text.Contains('E'))
        {
            var parts = text.Split('E');
            var exponent = int.Parse(parts[1], CultureInfo.InvariantCulture);
            text = exponent < -6 ? parts[0] + "e" + exponent.ToString(CultureInfo.InvariantCulture)
                : (n < 0 ? "-" : "") + "0." + new string('0', -exponent - 1) + parts[0].TrimStart('-').Replace(".", "");
        }
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static byte[] TimelineBytes(JsonElement summary, PlaytestEvidence evidence,
        PlaytestSharingRequest request, RecordingAsset video)
    {
        var t = evidence.Timeline!;
        if (t.Width > 8192 || t.Height > 8192 || t.Width * t.Height > 16_777_216 || t.Frames.Count > 36_000)
            throw new InvalidDataException("Recording dimensions or frame count exceed Cloud limits.");
        long previous = -1, observed = -1;
        var frames = t.Frames.Select(f =>
        {
            Int128 ticks = (Int128)f.Pts * t.TimeBaseNumerator * 1_000_000;
            var us = (ticks + t.TimeBaseDenominator / 2) / t.TimeBaseDenominator;
            if (us <= previous || us > MaxTime || f.RunUs > MaxTime || f.RunUs <= observed)
                throw new InvalidDataException("Invalid Cloud presentation or observation time.");
            previous = (long)us;
            observed = f.RunUs ?? observed;
            return new { frame = f.Number, ptsUs = previous, mediaUs = previous, f.RunUs };
        }).ToArray();
        var samples = new List<(long Time, object Value)>();
        void Add(long time, object value)
        {
            if (time > MaxTime || samples.Count >= 8192) throw new InvalidDataException("Cloud observation limit.");
            samples.Add((time, value));
        }
        if (request.Artifacts.Any(a => a.Kind == PlaytestEvidence.ActionsKind))
            foreach (var a in evidence.Actions!.Entries) Add(a.RunUs, new { a.Kind, a.Name, a.RunUs });
        if (request.Artifacts.Any(a => a.Kind == PlaytestEvidence.StatesKind))
            foreach (var s in evidence.States!.Entries)
                foreach (var (name, value) in s.Values)
                    Add(s.RunUs, new { kind = "state", name, s.RunUs, value = StateValue(value) });
        if (summary.TryGetProperty("playtestProgress", out var progress))
            foreach (var point in progress.GetProperty("checkpoints").EnumerateArray())
                foreach (var reach in point.GetProperty("reaches").EnumerateArray())
                {
                    var name = point.GetProperty("id").GetString();
                    var runUs = reach.GetProperty("runUs").GetInt64();
                    Add(runUs, reach.TryGetProperty("syncKey", out var syncKey)
                        ? new { kind = "checkpoint", name, runUs, syncKey }
                        : new { kind = "checkpoint", name, runUs });
                }
        var id = request.Identity;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id.RunId, id.ScenarioId, id.DefinitionVersion, id.ScenarioSha256, id.BuildId,
            commitSha = summary.GetProperty("commitSha"), schemaVersion = 1, video, t.Width, t.Height,
            frames, observations = samples.OrderBy(s => s.Time).Select(s => s.Value)
        }, JsonSerializerOptions.Web);
        if (bytes.Length > 2 * 1024 * 1024) throw new InvalidDataException("Cloud timeline exceeds 2 MiB.");
        if (ReviewedAnalysis.ContainsLikelySecret(System.Text.Encoding.UTF8.GetString(bytes)))
            throw new InvalidDataException("Check approved recording observations for sensitive fields.");
        return bytes;
    }
}
