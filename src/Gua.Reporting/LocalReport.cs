using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Gua.Reporting;

public sealed record ArtifactReference(string RunId, string Kind, string Path, long Bytes, string Sha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ArtifactId { get; init; }
}
public sealed record ReportEnvironment(string ProfileId, Guid DeviceId, string Platform, string BuildSha256);
public sealed record VisualCheckpoint(string Id, string Environment, int Width, int Height, string Status, string Reason,
    long? DifferentPixels, string? BaselineSha256, IReadOnlyList<ArtifactReference> Artifacts,
    string? BaselineBranch = null, string? BaselineSourceCommitSha = null, string? BaselineFailure = null)
{
    public VisualComponent? Component { get; init; }
    public VisualImages? Images { get; init; }
}
public sealed record ReportEnvelope(string RunId, string TestType, ReportEnvironment Environment, string? CommitSha,
    DateTimeOffset StartedAt, DateTimeOffset FinishedAt, string Status, int ExitCode,
    IReadOnlyList<ArtifactReference> Artifacts, string? JobId = null, string? AttemptId = null, UiCaseSummary? UiCases = null, IReadOnlyList<VisualCheckpoint>? VisualCheckpoints = null)
{
    public int SchemaVersion => 1;

    // Optional, separately selected Playtest projection. The original four documents stay unchanged.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlaytestProgressSha256 { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<TransferStatus>))]
public enum TransferStatus { LocalOnly, Pending, Submitted, Failed }

public sealed partial class LocalReport
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    public string DirectoryPath { get; }
    public string RunId { get; }

    public LocalReport(string runsDirectory, string runId)
    {
        if (!Regex.IsMatch(runId, @"\A[A-Za-z0-9_-]{1,128}\z")) throw new ArgumentException("Invalid run ID.");
        RunId = runId;
        var root = Directory.CreateDirectory(runsDirectory);
        RejectLink(root.FullName);
        DirectoryPath = Directory.CreateDirectory(Path.Combine(root.FullName, runId)).FullName;
        RejectLink(DirectoryPath);
    }

    private static void RejectLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Linked report path.");
    }

    // The adapter has exited before the runner consumes its manifest and finished files.
    public async Task SaveAsync(ReportEnvelope envelope, CancellationToken token = default)
    {
        if (envelope.RunId != RunId) throw new InvalidDataException("Envelope belongs to another run.");
        await VerifyArtifactsAsync(envelope.Artifacts, token);
        await WriteAsync("envelope.json", envelope, false, token);
    }

    private async Task VerifyArtifactsAsync(IReadOnlyList<ArtifactReference> artifacts, CancellationToken token)
    {
        RejectLink(DirectoryPath);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var artifact in artifacts)
        {
            if (artifact is null || artifact.RunId != RunId || string.IsNullOrWhiteSpace(artifact.Kind) ||
                string.IsNullOrEmpty(artifact.Path) || !paths.Add(artifact.Path)) throw new InvalidDataException("Invalid artifact reference.");
            using var input = OpenArtifact(artifact.Path);
            if (input.Length != artifact.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(input, token))
                .Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Artifact content does not match its reference.");
        }
    }

    // Bind the four published documents to their roles without interpreting Playtest verdicts.
    public async Task SavePlaytestAsync(ReportEnvelope envelope, CancellationToken token = default)
    {
        if (envelope.TestType != "playtest" || envelope.Artifacts.Count != 0)
            throw new InvalidDataException("Expected a Playtest envelope without preselected artifacts.");
        var saved = envelope with { Artifacts = await ReadAdapterArtifactsAsync(token) };
        await VerifyPlaytestAsync(saved, token);
        await WriteAsync("envelope.json", saved, false, token);
    }

    public FileStream OpenArtifact(string relativePath)
    {
        RejectLink(DirectoryPath);
        string path = DirectoryPath;
        foreach (var segment in relativePath.Split('/'))
        {
            if (segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || segment.Any(char.IsControl) ||
                Regex.IsMatch(segment, @"\A(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)", RegexOptions.IgnoreCase))
                throw new InvalidDataException("Invalid relative artifact path.");
            path = Path.Combine(path, segment);
            RejectLink(path);
        }
        if (relativePath.Equals("transfer.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Transfer state cannot be a result artifact.");
        return File.OpenRead(path);
    }

    private static readonly JsonSerializerOptions EnvelopeJson = new(Json)
    {
        RespectRequiredConstructorParameters = false, PropertyNameCaseInsensitive = false
    };

    public async Task<ReportEnvelope> ReadEnvelopeAsync(CancellationToken token = default)
    {
        using var input = OpenArtifact("envelope.json");
        using var doc = await JsonDocument.ParseAsync(input, new JsonDocumentOptions { AllowDuplicateProperties = false }, token);
        if (!doc.RootElement.TryGetProperty("schemaVersion", out var version) || version.GetInt32() != 1 ||
            doc.RootElement.Deserialize<ReportEnvelope>(EnvelopeJson) is not {} envelope ||
            envelope.RunId != RunId || envelope.Artifacts == null || envelope.Environment == null ||
            envelope.Artifacts.Any(a => a == null) || envelope.VisualCheckpoints?.Any(p => p?.Artifacts == null) == true)
            throw new InvalidDataException("Unexpected run envelope.");
        return envelope;
    }

    public async Task<byte[]> ReadVerifiedAsync(ArtifactReference artifact, int maxBytes, CancellationToken token = default)
    {
        if (artifact.RunId != RunId || artifact.Bytes <= 0 || artifact.Bytes > maxBytes)
            throw new InvalidDataException("Unexpected artifact run or size.");
        using var input = OpenArtifact(artifact.Path);
        if (input.Length != artifact.Bytes) throw new InvalidDataException("Artifact size changed.");
        byte[] bytes = new byte[(int)artifact.Bytes];
        await input.ReadExactlyAsync(bytes, token);
        if (!Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Artifact content changed.");
        return bytes;
    }

    public async Task<IReadOnlyList<ArtifactReference>> ReadAdapterArtifactsAsync(CancellationToken token = default)
    {
        RejectLink(DirectoryPath);
        string manifest = Path.Combine(DirectoryPath, "artifacts.json");
        try { RejectLink(manifest); }
        catch (FileNotFoundException) { return []; }
        using var input = File.OpenRead(manifest);
        var files = await JsonSerializer.DeserializeAsync<ArtifactReference[]>(input, Json, token)
            ?? throw new InvalidDataException("Empty artifact manifest.");
        if (files.Any(a => a == null)) throw new InvalidDataException("Missing artifact reference.");
        return files;
    }

    public Task SaveTransferAsync(TransferStatus status, CancellationToken token = default)
    {
        RejectLink(DirectoryPath);
        RejectLink(Path.Combine(DirectoryPath, "envelope.json"));
        return WriteAsync("transfer.json", new { schemaVersion = 1, runId = RunId, status }, true, token);
    }

    private async Task WriteAsync<T>(string name, T value, bool overwrite, CancellationToken token)
    {
        string stage = Path.Combine(DirectoryPath, Path.GetRandomFileName());
        var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (stream)
                await JsonSerializer.SerializeAsync(stream, value, Json, token);
            File.Move(stage, Path.Combine(DirectoryPath, name), overwrite);
        }
        finally { File.Delete(stage); }
    }
}
