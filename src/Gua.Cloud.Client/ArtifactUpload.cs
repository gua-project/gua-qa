using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gua.Cloud.Client;

public sealed partial class RunnerCloudClient
{
    public async Task AttachVisualImageAsync(string runId, string checkpoint, string role, Guid artifact,
        bool reviewedForSecrets, CancellationToken token = default)
    {
        if (!reviewedForSecrets || !permissions.HasFlag(RunnerPermissions.SubmitRuns))
            throw new UnauthorizedAccessException("Image sharing requires explicit approval.");
        if (!Regex.IsMatch(runId, @"\A[A-Za-z0-9_-]{1,128}\z") ||
            !Regex.IsMatch(checkpoint, @"\A[A-Za-z0-9_-]{1,128}\z") ||
            role is not ("actual" or "expected" or "diff") || artifact == Guid.Empty)
            throw new InvalidDataException("Invalid Visual image association.");
        using var owner = await LockAsync(token);
        var grant = await ExchangeAsync("runs:write", token);
        using var response = await RequestAsync(HttpMethod.Put, $"runs/{runId}/visual-checkpoints/{checkpoint}/images/{role}",
            grant.Access, new { artifact, reviewedForSecrets }, token, HttpStatusCode.Created, HttpStatusCode.OK);
    }

    // Callers supply the approved bytes, never a URL or an upload credential.
    public async Task<string> UploadArtifactAsync(string runId, string kind, ReadOnlyMemory<byte> bytes,
        string approvedSha256, bool reviewedForSecrets, CancellationToken token = default)
    {
        if (!permissions.HasFlag(RunnerPermissions.SubmitRuns) || !reviewedForSecrets)
            throw new UnauthorizedAccessException("Artifact sharing requires explicit approval.");
        int limit = ArtifactContent.MaxBytes(kind);
        if (!Regex.IsMatch(runId, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z") ||
            bytes.Length == 0 || bytes.Length > limit) throw new InvalidDataException("Invalid artifact.");
        // Keep a private snapshot across token exchange, reservation and PUT.
        byte[] content = bytes.ToArray();
        ArtifactContent.Validate(runId, kind, content);
        return await UploadSnapshotAsync(runId, kind, content, approvedSha256, token);
    }

    internal Task<string> UploadRecordingAsync(string runId, string kind, byte[] content, string sha256,
        CancellationToken token)
    {
        if (!permissions.HasFlag(RunnerPermissions.SubmitRuns)) throw new UnauthorizedAccessException();
        if (!Regex.IsMatch(runId, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,127}\z"))
            throw new InvalidDataException("Invalid recording Run.");
        if (kind == "video") ArtifactContent.Validate(runId, kind, content);
        else if (kind != "timeline" || content.Length is 0 or > 2 * 1024 * 1024)
            throw new InvalidDataException("Invalid recording timeline.");
        return UploadSnapshotAsync(runId, kind, content, sha256, token, recording: true);
    }

    internal async Task AttachPlaytestEvidenceAsync(string runId, JsonElement manifest, CancellationToken token)
    {
        if (!permissions.HasFlag(RunnerPermissions.SubmitRuns)) throw new UnauthorizedAccessException();
        if (!Regex.IsMatch(runId, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,127}\z"))
            throw new InvalidDataException("Invalid Playtest evidence Run.");
        using var owner = await LockAsync(token);
        var grant = await ExchangeAsync("runs:write", token);
        using var response = await RequestAsync(HttpMethod.Put, $"runs/{runId}/recording", grant.Access,
            manifest, token, HttpStatusCode.Created, HttpStatusCode.OK);
        if (Field(await ParseAsync(response, token), "runId") != runId) throw InvalidResponse();
    }

    private async Task<string> UploadSnapshotAsync(string runId, string kind, byte[] content, string approvedSha256,
        CancellationToken token, bool recording = false)
    {
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        if (!sha256.Equals(approvedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Artifact changed since approval.");
        object reservation = recording
            ? new { runId, kind, bytes = content.Length, sha256, reviewedForSecrets = true, approvedForSharing = true }
            : kind != "report"
            ? new { runId, kind, bytes = content.Length, sha256, reviewedForSecrets = true }
            : new { runId, kind, bytes = content.Length, sha256 };
        using var owner = await LockAsync(token);
        var grant = await ExchangeAsync("runs:write", token);
        using var reserved = await RequestAsync(HttpMethod.Post, "artifacts", grant.Access, reservation, token, HttpStatusCode.OK);
        var reply = await ParseAsync(reserved, token);
        string id = Field(reply, "id");
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,128}\z")) throw InvalidResponse();
        string path = "artifacts/" + id;
        switch (Field(reply, "state"))
        {
            case "ready": return id;
            case "reserved":
                string upload = Field(reply, "uploadToken");
                if (!Regex.IsMatch(upload, @"\A[A-Za-z0-9_-]+\z")) throw InvalidResponse();
                using (var body = new ByteArrayContent(content))
                {
                    body.Headers.ContentType = new MediaTypeHeaderValue(kind switch
                    {
                        "video" => "video/mp4", "image" => "image/png", _ => "application/json"
                    });
                    using var sent = await RequestAsync(HttpMethod.Put, path, upload, body, token, HttpStatusCode.NoContent);
                }
                break;
            case "writing": break;
            default: throw InvalidResponse();
        }
        using var done = await RequestAsync(HttpMethod.Post, path + "/complete", grant.Access, null, token, HttpStatusCode.NoContent);
        return id;
    }
}
