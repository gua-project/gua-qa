using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Reporting;
using Gua.Execution.Cloud;

namespace Gua.QA.Cli;

internal sealed record VisualBaseline(string Name, string Environment, int Width, int Height, string? Sha256 = null, string? BaselineBranch = null)
{
    internal void Validate()
    {
        Settings.CheckId(Name);
        Settings.CheckId(Environment);
        if (BaselineBranch != null && !CloudJobWorker.ValidBranch(BaselineBranch)) throw new InvalidDataException("Invalid baseline branch.");
        if (Width <= 0 || Height <= 0) throw new InvalidDataException("Expected positive baseline dimensions.");
        if (Sha256 != null) Settings.Hash(Sha256, 64);
    }
}

internal sealed class LocalBaselines(string stateDirectory, VisualBaseline baseline, CloudSettings? cloud = null)
{
    private string CacheDirectory()
    {
        var key = baseline.BaselineBranch != null
            ? JsonSerializer.SerializeToUtf8Bytes(new { origin = cloud == null ? null : new Uri(cloud.Origin).GetLeftPart(UriPartial.Authority), project = cloud?.Project, baseline.BaselineBranch, baseline.Name, baseline.Environment, baseline.Width, baseline.Height })
            : JsonSerializer.SerializeToUtf8Bytes(new { baseline.Name, baseline.Environment, baseline.Width, baseline.Height });
        return Path.Combine(stateDirectory, "baselines", Convert.ToHexStringLower(SHA256.HashData(key)));
    }

    internal sealed record Approval(string Project, string Name, string Environment, int Width, int Height,
        string Artifact, string ApprovedBy, long ApprovedAt, string Sha256, string RunId, string? BaselineBranch = null, string? SourceCommitSha = null);

    internal Approval ReviewedRecord(string path, string? project)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 16384) throw new InvalidDataException("Approval exceeds 16 KiB.");
        return Review(JsonSerializer.Deserialize<Approval>(file, Settings.Json), project);
    }

    internal Approval Review(Approval? approval, string? project, ResolvedBaseline? pin = null)
    {
        if (project == null || approval == null || approval.Project != project ||
            approval.BaselineBranch != baseline.BaselineBranch ||
            pin != null && (pin.Artifact != approval.Artifact || pin.SourceCommitSha != approval.SourceCommitSha ||
                !pin.Sha256.Equals(approval.Sha256, StringComparison.OrdinalIgnoreCase)) ||
            approval.Name != baseline.Name || approval.Environment != baseline.Environment ||
            approval.Width != baseline.Width || approval.Height != baseline.Height ||
            !Guid.TryParse(approval.Artifact, out _) || string.IsNullOrWhiteSpace(approval.ApprovedBy) ||
            string.IsNullOrWhiteSpace(approval.RunId) || approval.ApprovedAt <= 0)
            throw new InvalidDataException("Approval must match the configured Cloud project and baseline.");
        Settings.Hash(approval.Sha256, 64);
        if (approval.SourceCommitSha != null) Settings.Hash(approval.SourceCommitSha, 40);
        return approval;
    }

    internal string Approve(string png, string reviewedDigest)
    {
        using var file = File.OpenRead(png);
        return Approve(file, reviewedDigest);
    }

    internal string Approve(Stream file, string reviewedDigest)
    {
        Settings.Hash(reviewedDigest, 64);
        byte[] bytes = ReadVerified(file, reviewedDigest);
        var directory = Directory.CreateDirectory(CacheDirectory()).FullName;
        string digest = reviewedDigest.ToLowerInvariant();
        // Publish the content before the pointer so concurrent runs see a complete version.
        WriteAtomic(Path.Combine(directory, digest + ".png"), bytes);
        WriteAtomic(Path.Combine(directory, "current"), System.Text.Encoding.ASCII.GetBytes(digest));
        return digest;
    }

    internal string ApprovalPath(ResolvedBaseline pin)
    {
        Settings.Hash(pin.Sha256, 64);
        Settings.Hash(pin.SourceCommitSha, 40);
        if (!Guid.TryParseExact(pin.Artifact, "D", out var id)) throw new InvalidDataException("Invalid baseline artifact.");
        return Path.Combine(CacheDirectory(), $"{id:D}-{pin.Sha256.ToLowerInvariant()}.json");
    }

    internal void StoreReviewed(Approval approval, Stream file, bool publish)
    {
        var bytes = ReadVerified(file, approval.Sha256);
        var directory = Directory.CreateDirectory(CacheDirectory()).FullName;
        var digest = approval.Sha256.ToLowerInvariant();
        WriteAtomic(Path.Combine(directory, digest + ".png"), bytes);
        if (approval.SourceCommitSha != null)
            WriteAtomic(ApprovalPath(new(approval.Name, approval.Environment, approval.Width, approval.Height,
                approval.Artifact, digest, approval.SourceCommitSha)), JsonSerializer.SerializeToUtf8Bytes(approval, Settings.Json));
        if (publish) WriteAtomic(Path.Combine(directory, digest + ".approval.json"), JsonSerializer.SerializeToUtf8Bytes(approval, Settings.Json));
        if (publish) WriteAtomic(Path.Combine(directory, "current"), System.Text.Encoding.ASCII.GetBytes(digest));
    }

    internal Approval? LocalApproval(string digest)
    {
        var path = Path.Combine(CacheDirectory(), digest + ".approval.json");
        if (!File.Exists(path)) return null;
        var approval = ReviewedRecord(path, cloud?.Project);
        if (!digest.Equals(approval.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Cached approval digest mismatch.");
        return approval;
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        string tmp = path + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllBytes(tmp, bytes); File.Move(tmp, path, overwrite: true); }
        finally { File.Delete(tmp); }
    }

    private byte[] ReadVerified(string path, string digest)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return ReadVerified(file, digest);
    }

    internal byte[] ReadVerified(Stream file, string digest)
    {
        if (file.Length is < 45 or > 67108864) throw new InvalidDataException("Invalid baseline PNG size.");
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest, StringComparison.OrdinalIgnoreCase) ||
            !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8)) != 13 || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)) != baseline.Width ||
            BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)) != baseline.Height ||
            !bytes.AsSpan(bytes.Length - 8, 4).SequenceEqual("IEND"u8))
            throw new InvalidDataException("Baseline digest, PNG header or dimensions do not match.");
        return bytes;
    }

    internal string Configure(ProcessStartInfo start, string runDirectory)
    {
        string root = Path.Combine(runDirectory, "baseline");
        // Prefixes also make Windows device names safe as path components.
        string name = "test-" + baseline.Name;
        string variant = "env-" + baseline.Environment;
        Directory.CreateDirectory(Path.Combine(root, name));
        start.Environment["GUA_QA_BASELINE_DIRECTORY"] = root;
        start.Environment["GUA_QA_BASELINE_NAME"] = name;
        start.Environment["GUA_QA_BASELINE_VARIANT"] = variant;
        start.Environment.Remove("GUA_UPDATE_BASELINES");
        return Path.Combine(root, name, variant + ".png");
    }

    internal ArtifactReference? Prepare(ProcessStartInfo start, string runDirectory, string runId)
    {
        string output = Configure(start, runDirectory);
        string cache = CacheDirectory();
        string? digest = baseline.Sha256;
        byte[] bytes;
        try
        {
            if (digest == null)
            {
                using var pointer = new FileStream(Path.Combine(cache, "current"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var reader = new StreamReader(pointer);
                digest = reader.ReadToEnd();
            }
            Settings.Hash(digest, 64);
            bytes = ReadVerified(Path.Combine(cache, digest.ToLowerInvariant() + ".png"), digest);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        File.WriteAllBytes(output, bytes);
        return new(runId, "approved-baseline", Path.GetRelativePath(runDirectory, output).Replace(Path.DirectorySeparatorChar, '/'), bytes.Length, digest.ToLowerInvariant());
    }
}
