using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

[assembly: InternalsVisibleTo("Gua.Cloud.Client.Tests")]

namespace Gua.Cloud.Client;

[Flags]
public enum RunnerPermissions { None = 0, SubmitRuns = 1, WorkJobs = 2, ReadBaselines = 4, SubmitAnalyses = 8 }

public sealed record RunnerIdentity(string Id, string Project, string Name);

public sealed partial class RunnerCloudClient : IDisposable
{
    private readonly RunnerEndpoint endpoint;
    private readonly string? runnerId;
    private readonly RunnerPermissions permissions;
    private readonly IRunnerCredentialSource credentials;
    private readonly HttpClient http;
    private readonly string lockDirectory;

    public RunnerCloudClient(RunnerEndpoint endpoint, string? runnerId = null,
        RunnerPermissions permissions = RunnerPermissions.None, IRunnerCredentialSource? credentials = null)
        : this(endpoint, runnerId, permissions, credentials ?? RunnerCredentialStore.ForCurrentUser(),
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false },
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Gua.Playtest", "registration-locks")) { }

    internal RunnerCloudClient(RunnerEndpoint endpoint, string? runnerId, RunnerPermissions permissions,
        IRunnerCredentialSource credentials, HttpMessageHandler handler, string lockDirectory)
    {
        if (permissions != RunnerPermissions.None && string.IsNullOrWhiteSpace(runnerId))
            throw new ArgumentException("An expected runner ID is required for writes.", nameof(runnerId));
        this.endpoint = endpoint;
        this.runnerId = runnerId;
        this.permissions = permissions;
        this.credentials = credentials;
        this.lockDirectory = lockDirectory;
        http = new HttpClient(handler) { BaseAddress = endpoint.Root, Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 8192 };
    }

    public string Project => endpoint.Project;

    // Isolate local job receipts across origins, projects and runner registrations.
    public string RegistrationKey => endpoint.RegistrationKey(runnerId);

    public async Task<RunnerIdentity> GetSelfAsync(CancellationToken token = default)
    {
        using var owner = await LockAsync(token);
        var grant = await ExchangeAsync("runner:self", token);
        using var reply = await RequestAsync(HttpMethod.Get, "self", grant.Access, null, token, HttpStatusCode.OK);
        var identity = await ParseAsync(reply, token);
        if (Field(identity, "id") != grant.Id || Field(identity, "project") != endpoint.Project)
            throw InvalidResponse();
        return new(grant.Id, endpoint.Project, Field(identity, "name"));
    }

    public async Task SubmitRunAsync(JsonElement run, CancellationToken token = default)
    {
        string expected = Field(run, "runId");
        using var reply = await PostAsync(RunnerPermissions.SubmitRuns, "runs", run, token,
            HttpStatusCode.Created, HttpStatusCode.OK);
        if (Field(await ParseAsync(reply, token), "runId") != expected) throw InvalidResponse();
    }

    internal async Task SubmitAnalysisAsync(string runId, Guid id, JsonElement body,
        Func<CancellationToken, Task<IAsyncDisposable?>> authorize, CancellationToken token)
    {
        if (!permissions.HasFlag(RunnerPermissions.SubmitAnalyses)) throw new UnauthorizedAccessException();
        using var owner = await LockAsync(token);
        var grant = await ExchangeAsync("analyses:write", token);
        using var check = await RequestAsync(HttpMethod.Get, "analysis-capabilities", grant.Access, null, token, HttpStatusCode.OK);
        var capability = await ParseAsync(check, token);
        if (Field(capability, "project") != Project || Field(capability, "runnerId") != grant.Id ||
            !capability.TryGetProperty("schemaVersion", out var version) || version.GetInt32() != 1 ||
            !capability.TryGetProperty("qaAnalysis", out var enabled) || enabled.ValueKind != JsonValueKind.True)
            throw new UnauthorizedAccessException("Analysis import unavailable.");
        // A previous consent or a successful capability check alone is never a grant to send.
        await using var lease = await authorize(token) ?? throw new UnauthorizedAccessException();
        using var reply = await RequestAsync(HttpMethod.Put, $"runs/{runId}/analyses/{id:D}", grant.Access,
            body, token, HttpStatusCode.Created, HttpStatusCode.OK);
        if (Field(await ParseAsync(reply, token), "analysisId") != id.ToString("D")) throw InvalidResponse();
    }

    public async Task<JsonElement?> ClaimAsync(JsonElement advertisement, CancellationToken token = default)
    {
        using var reply = await PostAsync(RunnerPermissions.WorkJobs, "claim", advertisement, token,
            HttpStatusCode.NoContent, HttpStatusCode.OK);
        return reply.StatusCode == HttpStatusCode.NoContent ? null : await ParseAsync(reply, token);
    }

    public async Task<byte[]> ReadBaselineAsync(string name, string environment, int width, int height, string branch,
        Guid? artifact, string? digest, bool image, CancellationToken token)
    {
        if (!permissions.HasFlag(RunnerPermissions.ReadBaselines)) throw new UnauthorizedAccessException("Baseline access disabled.");
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_-]{1,128}\z") || !Regex.IsMatch(environment, @"\A[A-Za-z0-9_-]{1,128}\z"))
            throw new ArgumentException("Invalid baseline key.");
        string path = $"baselines/{name}/{environment}/{width}/{height}?baselineBranch={Uri.EscapeDataString(branch)}";
        if (artifact != null) path += $"&artifact={artifact:D}";
        if (digest != null) path += "&sha256=" + Uri.EscapeDataString(digest);
        if (image) path += "&format=png";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        HttpResponseMessage reply;
        // A new grant revokes the previous token. Release the exchange lock once the
        // server has authorized the GET so heartbeat can proceed during the download.
        using (await LockAsync(timeout.Token))
        {
            var grant = await ExchangeAsync("baselines:read", timeout.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new("Bearer", grant.Access);
            reply = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        using (reply)
        {
            reply.EnsureSuccessStatusCode();
            int limit = image ? ArtifactContent.MaxBytes("image") : 16384;
            try { await reply.Content.LoadIntoBufferAsync(limit, timeout.Token); }
            catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
            { throw new InvalidDataException("Oversized baseline response.", e); }
            return await reply.Content.ReadAsByteArrayAsync(timeout.Token);
        }
    }

    public Task HeartbeatAsync(string jobId, string attemptId, CancellationToken token = default) =>
        UpdateAttemptAsync(jobId, attemptId, "heartbeat", new { }, token);

    public Task CompleteAsync(string jobId, string attemptId, JsonElement completion, CancellationToken token = default) =>
        UpdateAttemptAsync(jobId, attemptId, "complete", completion, token);

    private async Task UpdateAttemptAsync(string job, string attempt, string operation, object body, CancellationToken token)
    {
        static bool Valid(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,128}\z");
        if (!Valid(job) || !Valid(attempt)) throw new ArgumentException("Invalid job or attempt ID.");
        using var reply = await PostAsync(RunnerPermissions.WorkJobs, $"jobs/{job}/attempts/{attempt}/{operation}",
            body, token, HttpStatusCode.NoContent);
    }

    private async Task<HttpResponseMessage> PostAsync(RunnerPermissions permission, string path, object body,
        CancellationToken token, params HttpStatusCode[] accepted)
    {
        if (!permissions.HasFlag(permission)) throw new UnauthorizedAccessException("Runner operation disabled.");
        using var owner = await LockAsync(token);
        var grant = await ExchangeAsync(permission == RunnerPermissions.WorkJobs ? "jobs:work" : "runs:write", token);
        return await RequestAsync(HttpMethod.Post, path, grant.Access, body, token, accepted);
    }

    private async Task<FileStream> LockAsync(CancellationToken token)
    {
        Directory.CreateDirectory(lockDirectory);
        string path = Path.Combine(lockDirectory, endpoint.LockName);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
            catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33 ||
                !OperatingSystem.IsWindows() && (e.HResult & 0xffff) is 11 or 35)
            {
                await Task.Delay(50, token);
            }
        }
    }

    private async Task<(string Id, string Access)> ExchangeAsync(string scope, CancellationToken token)
    {
        byte[] secret = credentials.Read(endpoint);
        string registration;
        try
        {
            RunnerCredentialStore.Validate(secret);
            registration = Encoding.ASCII.GetString(secret);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }

        using var reply = await RequestAsync(HttpMethod.Post, "token?scope=" + scope, registration, null, token, HttpStatusCode.OK);
        var json = await ParseAsync(reply, token);
        string id = Field(json, "id"), access = Field(json, "accessToken");
        if (Field(json, "scope") != scope || runnerId != null && runnerId != id ||
            !json.TryGetProperty("expiresAt", out var expiry) || expiry.ValueKind != JsonValueKind.Number ||
            !expiry.TryGetInt64(out long seconds) || seconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
            !Regex.IsMatch(access, @"\A[A-Za-z0-9_-]+\z"))
            throw InvalidResponse();
        return (id, access);
    }

    private async Task<HttpResponseMessage> RequestAsync(HttpMethod method, string path, string bearer,
        object? body, CancellationToken token, params HttpStatusCode[] accepted)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        if (body != null) request.Content = body as HttpContent ?? JsonContent.Create(body);
        // Claims can include up to 128 immutable checkpoint references.
        bool claim = path == "claim";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(http.Timeout);
        var reply = await http.SendAsync(request, claim ? HttpCompletionOption.ResponseHeadersRead :
            HttpCompletionOption.ResponseContentRead, timeout.Token);
        if (claim)
        {
            try { await reply.Content.LoadIntoBufferAsync(128 * 1024, timeout.Token); }
            catch { reply.Dispose(); throw; }
        }
        if (accepted.Contains(reply.StatusCode)) return reply;
        var status = reply.StatusCode;
        reply.Dispose();
        throw new HttpRequestException("Cloud rejected the runner request.", null, status);
    }

    private static async Task<JsonElement> ParseAsync(HttpResponseMessage reply, CancellationToken token)
    {
        try
        {
            using var document = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(token),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            return document.RootElement.Clone();
        }
        catch (JsonException) { throw InvalidResponse(); }
    }

    private static string Field(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String && field.GetString() is { Length: > 0 } value ? value : throw InvalidResponse();

    private static InvalidDataException InvalidResponse() => new("Invalid Cloud runner response.");
    public void Dispose() => http.Dispose();
}
