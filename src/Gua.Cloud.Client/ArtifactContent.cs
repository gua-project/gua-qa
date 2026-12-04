using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gua.Cloud.Client;

public static class ArtifactContent
{
    public static int MaxBytes(string kind) => kind switch
    {
        "report" => 4096,
        "log" => 64 * 1024,
        "image" => 8 * 1024 * 1024,
        "video" => 64 * 1024 * 1024,
        _ => throw new InvalidDataException("Unsupported Cloud artifact kind.")
    };

    private sealed record Summary(string RunId, string Status, string Reason, string Origin, bool PostProcessingComplete);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static void Validate(string runId, string kind, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxBytes(kind)) throw new InvalidDataException("Invalid artifact size.");
        if (kind == "log")
        {
            var entries = JsonSerializer.Deserialize<JsonElement>(bytes);
            if (!bytes.SequenceEqual(ShareableLog.FromGuaLogs(entries)))
                throw new InvalidDataException("Expected a canonical shareable log without message text.");
            return;
        }
        if (kind == "image")
        {
            if (!ReviewPng.Valid(bytes)) throw new InvalidDataException("Expected a metadata-free screenshot PNG.");
            return;
        }
        if (kind == "video")
        {
            if (!ValidMovie(bytes)) throw new InvalidDataException("Expected a reviewed non-fragmented MP4.");
            return;
        }
        var summary = JsonSerializer.Deserialize<Summary>(bytes, Json);
        if (summary == null || summary.RunId != runId ||
            summary.Status is not ("Passed" or "Failed" or "Invalid" or "TimedOut" or "Aborted" or "Unverified") ||
            summary.Origin is not ("Contract" or "Condition" or "Host" or "Planner" or "Budget" or "Clock" or "User" or "Runner") ||
            summary.Reason is not ("InvalidContract" or "ObservationContractViolation" or "FailureCondition" or
                "PreparationTimeout" or "ActionFailed" or "ActionUnconfirmed" or "PlannerTimeout" or "ExecutionError" or
                "PlannerOutputInvalid" or "PlannerUsageLimit" or "PlannerConnectionFailure" or "Cancelled" or
                "MaxDuration" or "GoalImpossible" or "ActionsExhausted" or "DecisionsExhausted" or "RecoveryExhausted" or
                "WaitExpired" or "SuccessUnconfirmed" or "ExplorationFinished" or "GoalSatisfied") ||
            !bytes.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(summary, Json)))
            throw new InvalidDataException("Expected the canonical Cloud result summary.");
    }

    private static bool ValidMovie(ReadOnlySpan<byte> bytes)
    {
        var seen = new HashSet<string>();
        for (int i = 0; !bytes.IsEmpty && i < 12; i++)
        {
            if (bytes.Length < 8) return false;
            uint length = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            if (length < 8 || length > bytes.Length) return false;
            string type = Encoding.ASCII.GetString(bytes.Slice(4, 4));
            if (i == 0)
            {
                if (type != "ftyp" || length < 16 || length % 4 != 0 ||
                    Encoding.ASCII.GetString(bytes.Slice(8, 4)) is not ("isom" or "iso2" or "mp41" or "mp42" or "avc1"))
                    return false;
            }
            else if (type is not ("free" or "moov" or "mdat")) return false;
            if (type != "free" && (!seen.Add(type) || length == 8)) return false;
            bytes = bytes[(int)length..];
        }
        return bytes.IsEmpty && seen.Contains("moov") && seen.Contains("mdat");
    }
}
