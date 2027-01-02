using System.Text.Json;
using Gua.Reporting;

namespace Gua.QA.Cli;

internal static class LocalRuns
{
    private static string RunsDirectory(string stateDirectory)
    {
        string path = Path.Combine(stateDirectory, "runs");
        if (Directory.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Linked runs directory.");
        return path;
    }

    internal static LocalReport Open(string stateDirectory, string runId)
    {
        Settings.CheckId(runId);
        string runs = RunsDirectory(stateDirectory);
        string directory = Path.Combine(runs, runId);
        if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) ||
            !File.Exists(Path.Combine(directory, "envelope.json")))
            throw new InvalidDataException("No completed local report for this run.");
        var report = new LocalReport(runs, runId);
        using var input = report.OpenArtifact("envelope.json");
        if (input.Length > 16 * 1024 * 1024) throw new InvalidDataException("Oversized run envelope.");
        return report;
    }

    internal static async Task<ReportEnvelope?> LatestAsync(string stateDirectory, string? visualProfile, CancellationToken token)
    {
        string path = RunsDirectory(stateDirectory);
        if (!Directory.Exists(path)) return null;
        ReportEnvelope? latest = null;
        int skipped = 0;
        foreach (string directory in Directory.EnumerateDirectories(path))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) ||
                    !File.Exists(Path.Combine(directory, "envelope.json"))) continue;
                var report = Open(stateDirectory, Path.GetFileName(directory));
                var item = await report.ReadEnvelopeAsync(token);
                Settings.CheckId(item.Environment.ProfileId);
                Settings.CheckId(item.Status);
                if (item.FinishedAt == default || item.FinishedAt < item.StartedAt)
                    throw new InvalidDataException("Invalid completion time.");
                if (visualProfile != null && (item.Environment.ProfileId != visualProfile || item.TestType != "visual")) continue;
                if (latest == null || item.FinishedAt > latest.FinishedAt ||
                    item.FinishedAt == latest.FinishedAt && string.CompareOrdinal(item.RunId, latest.RunId) > 0)
                    latest = item;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException or InvalidOperationException or ArgumentException or FormatException)
            {
                skipped++;
            }
        }
        if (skipped != 0) Console.Error.WriteLine($"Skipped {skipped} unreadable run report(s).");
        return latest;
    }
}
