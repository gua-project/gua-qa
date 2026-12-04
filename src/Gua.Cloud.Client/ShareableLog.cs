using System.Text.Json;

namespace Gua.Cloud.Client;

public static class ShareableLog
{
    // Accept the array returned by GuaContext.GetLogsJson(). Only these two fields are shared.
    public static byte[] FromGuaLogs(JsonElement entries)
    {
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > 1024)
            throw new InvalidDataException("Expected at most 1024 log entries.");
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            long previous = 0;
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("sequence", out var sequence) ||
                    sequence.ValueKind != JsonValueKind.Number || !sequence.TryGetInt64(out long n) ||
                    n <= previous || n > 9007199254740991 || !entry.TryGetProperty("level", out var level) ||
                    level.ValueKind != JsonValueKind.String || level.GetString() is not ("trace" or "debug" or "info" or "warn" or "error"))
                    throw new InvalidDataException("Invalid log sequence or level.");
                previous = n;
                writer.WriteStartObject();
                writer.WriteNumber("sequence", n);
                writer.WriteString("level", level.GetString());
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return buffer.ToArray();
    }
}
