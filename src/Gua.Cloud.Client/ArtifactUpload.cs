using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Gua.Cloud.Client;

public sealed partial class RunnerCloudClient
{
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
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        if (!sha256.Equals(approvedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Artifact changed since approval.");
        object reservation = kind is "video" or "image"
            ? new { runId, kind, bytes = content.Length, sha256, reviewedForSecrets }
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
