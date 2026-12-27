using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Reporting;
using Gua.Reporting.Cloud;

namespace Gua.QA.Cli;

internal static class PlaytestDelivery
{
    internal sealed record Permission(int SchemaVersion, string RunId, CloudSettings Cloud, string PolicyKey,
        bool ReviewedForSecrets, PlaytestApproval[] Artifacts);

    // Re-read the Runner's policy on each attempt and keep it open for the operation.
    internal static FileStream HoldProfile(Settings initial, string profileId, bool recording = true)
    {
        var path = initial.ConfigurationPath ?? throw new InvalidDataException("Missing Runner configuration.");
        var file = File.OpenRead(path);
        try
        {
            var current = Settings.Read(file);
            if (current.StateDirectory != initial.StateDirectory || current.Cloud != initial.Cloud || current.Cloud == null ||
                !initial.Profiles.TryGetValue(profileId, out var original) ||
                !current.Profiles.TryGetValue(profileId, out var profile) || profile.Test.Type != "playtest" ||
                original.DeviceId != profile.DeviceId || original.Source != profile.Source ||
                profile.Output != "cloud" || recording && !profile.DeclarePlaytestRecording) throw new UnauthorizedAccessException("Playtest sharing is disabled.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static Task SendSummaryAsync(Settings settings, string runId, RunnerCloudClient client, CancellationToken token) =>
        new RunOutbox(settings.StateDirectory).SendSummaryAsync(runId, client,
            (body, profileId, cancellation) => Task.FromResult<IAsyncDisposable?>(HoldProfile(settings, profileId, body.TryGetProperty("recording", out _))), token);

    internal sealed class Lease(FileStream config, FileStream approval) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await approval.DisposeAsync(); }
            finally { await config.DisposeAsync(); }
        }
    }

    internal static void CheckApprovalPath(string runs, string path)
    {
        static bool Inside(string parent, string child)
        {
            var relative = Path.GetRelativePath(parent, child);
            return !Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        if (Inside(runs, path)) throw new InvalidDataException("Keep the Runner approval outside adapter output.");
        // A link in the approval path could point back into a Run. Stop at the
        // common ancestor so system aliases shared by both paths are harmless.
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Linked approval.");
        for (var parent = new FileInfo(path).Directory; parent != null && !Inside(parent.FullName, runs); parent = parent.Parent)
            if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Linked approval.");
    }

    internal static async Task DeliverAsync(Settings settings, string runId, RunnerCloudClient client,
        string permissionPath, bool retry, CancellationToken token)
    {
        var runs = Path.Combine(settings.StateDirectory, "runs");
        var report = new LocalReport(runs, runId);
        var envelope = await report.ReadEnvelopeAsync(token);
        if (envelope.TestType != "playtest") throw new InvalidDataException("Expected a Playtest Run.");
        var path = Path.GetFullPath(permissionPath);
        FileStream OpenApproval()
        {
            CheckApprovalPath(runs, path);
            return File.OpenRead(path);
        }
        Permission Read(FileStream file)
        {
            if (file.Length > 16 * 1024) throw new InvalidDataException("Oversized approval.");
            var permission = JsonSerializer.Deserialize<Permission>(file, Settings.Json);
            if (permission is not { SchemaVersion: 1, ReviewedForSecrets: true } || permission.RunId != runId ||
                permission.Cloud != settings.Cloud || string.IsNullOrWhiteSpace(permission.PolicyKey) ||
                permission.PolicyKey.StartsWith("review:", StringComparison.Ordinal) || permission.Artifacts.Any(a => a == null))
                throw new UnauthorizedAccessException("Missing approval for this Run and destination.");
            return permission;
        }

        var queue = new RunOutbox(settings.StateDirectory);
        if (!retry)
        {
            using var profile = HoldProfile(settings, envelope.Environment.ProfileId);
            using var input = OpenApproval();
            var approved = Read(input);
            await queue.PrepareReviewedPlaytestAsync(runId, client.RegistrationKey, approved.PolicyKey, approved.Artifacts, token);
        }
        await queue.SendPlaytestEvidenceAsync(runId, client, (request, _) =>
        {
            var profile = HoldProfile(settings, envelope.Environment.ProfileId);
            FileStream? file = null;
            try
            {
                file = OpenApproval();
                var permission = Read(file);
                if (permission.PolicyKey != request.PolicyKey ||
                    !permission.Artifacts.OrderBy(a => a.Kind, StringComparer.Ordinal).SequenceEqual(request.Artifacts))
                    throw new UnauthorizedAccessException("Playtest sharing approval changed.");
                return Task.FromResult<IAsyncDisposable?>(new Lease(profile, file));
            }
            catch { file?.Dispose(); profile.Dispose(); throw; }
        }, token);
    }
}
