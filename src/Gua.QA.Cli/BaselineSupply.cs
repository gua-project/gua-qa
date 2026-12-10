using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Execution.Cloud;
using Gua.Reporting;

namespace Gua.QA.Cli;

internal sealed record BaselineSupply(ArtifactReference? Image, string? Branch, string? SourceCommitSha, string? Failure)
{
    internal static async Task<BaselineSupply> ResolveAsync(Settings settings, VisualBaseline configured,
        JobAttempt attempt, RunnerCloudClient? reader, ProcessStartInfo start, string directory, CancellationToken token)
    {
        var assignment = attempt.Assignment;
        bool assigned = assignment.BaselineBranch != null;
        string? branch = assignment.BaselineBranch ?? configured.BaselineBranch;
        var key = configured with { BaselineBranch = branch };
        LocalBaselines Cache(VisualBaseline spec) => new(settings.StateDirectory, spec, settings.Cloud);
        var cache = Cache(key);
        var output = cache.Configure(start, directory);
        BaselineSupply Missing(string reason)
        {
            File.Delete(output);
            return new(null, branch, null, reason);
        }
        try
        {
            ResolvedBaseline? pin = null;
            if (assigned)
            {
                var matches = (assignment.Baselines ?? []).Where(b => b != null && b.Name == key.Name &&
                    b.Environment == key.Environment && b.Width == key.Width && b.Height == key.Height).Take(2).ToArray();
                if (matches.Length == 0) return Missing("unapproved");
                if (matches.Length != 1) return Missing("verification_failed");
                pin = matches[0];
                cache = Cache(key with { Sha256 = pin.Sha256 });
                string record = cache.ApprovalPath(pin);
                if (File.Exists(record))
                {
                    cache.Review(JsonSerializer.Deserialize<LocalBaselines.Approval>(await File.ReadAllBytesAsync(record, token),
                        Settings.Json), settings.Cloud?.Project, pin);
                    if (cache.Prepare(start, directory, attempt.RunId) is {} hit) return new(hit, branch, pin.SourceCommitSha, null);
                }
            }
            else
            {
                if (cache.Prepare(start, directory, attempt.RunId) is {} local)
                {
                    var approval = branch == null ? null : cache.LocalApproval(local.Sha256);
                    return new(local, branch, approval?.SourceCommitSha, null);
                }
                if (branch == null || reader == null) return Missing("unapproved");
            }
            if (reader == null || settings.Cloud == null) return Missing("fetch_failed");
            var id = pin == null ? (Guid?)null : Guid.Parse(pin.Artifact);
            byte[] json;
            try { json = await reader.ReadBaselineAsync(key.Name, key.Environment, key.Width, key.Height, branch!,
                id, pin?.Sha256 ?? key.Sha256, false, token); }
            catch (HttpRequestException e) when (!assigned && e.StatusCode == HttpStatusCode.NotFound) { return Missing("unapproved"); }
            var reviewed = cache.Review(JsonSerializer.Deserialize<LocalBaselines.Approval>(json, Settings.Json), settings.Cloud.Project, pin);
            if (reviewed.SourceCommitSha == null || !assigned && key.Sha256 != null &&
                !key.Sha256.Equals(reviewed.Sha256, StringComparison.OrdinalIgnoreCase)) return Missing("verification_failed");
            byte[] png = await reader.ReadBaselineAsync(key.Name, key.Environment, key.Width, key.Height, branch!,
                Guid.Parse(reviewed.Artifact), reviewed.Sha256, true, token);
            using var input = new MemoryStream(png);
            cache.StoreReviewed(reviewed, input, !assigned);
            var image = Cache(key with { Sha256 = reviewed.Sha256 }).Prepare(start, directory, attempt.RunId);
            return image == null ? Missing("fetch_failed") : new(image, branch, reviewed.SourceCommitSha, null);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException) { return Missing("verification_failed"); }
        catch (Exception e) when (e is IOException or HttpRequestException or UnauthorizedAccessException or PlatformNotSupportedException or System.ComponentModel.Win32Exception ||
            e is OperationCanceledException && !token.IsCancellationRequested) { return Missing("fetch_failed"); }
    }
}
