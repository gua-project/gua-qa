using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Gua.Execution;

// Paths are relative to the administrator's product root. Hash the executable inside
// an app bundle, so directory products and single-file products use the same contract.
public sealed record Product(string ProductPath, string EntryPoint, string Sha256, string? CommitSha = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public CheckoutSources? Sources { get; internal init; }

    public async Task<VerifiedProduct> VerifyAsync(string approvedRoot, CancellationToken token)
    {
        if (CommitSha is not null && !Regex.IsMatch(CommitSha, @"\A[0-9a-fA-F]{40}\z"))
            throw new InvalidDataException("Invalid commit SHA.");
        string product = Resolve(approvedRoot, ProductPath);
        string entry = Resolve(approvedRoot, EntryPoint);
        if (entry != product && !IsWithin(product, entry))
            throw new InvalidDataException("Entry point is outside the product.");
        await using var stream = File.OpenRead(entry);
        string digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
        if (!digest.Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Product hash mismatch.");
        return new VerifiedProduct(product, entry, digest, CommitSha) { Sources = Sources };
    }

    internal static bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static string Resolve(string root, string relative)
    {
        if (!Path.IsPathFullyQualified(root) || Path.IsPathRooted(relative) || string.IsNullOrWhiteSpace(relative))
            throw new InvalidDataException("Expected an absolute root and a relative product path.");
        var full = Path.GetFullPath(relative, Path.GetFullPath(root));
        if (!IsWithin(root, full)) throw new InvalidDataException("Path outside approved root.");
        for (string? part = full; part != null && IsWithin(root, part); part = Path.GetDirectoryName(part))
            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Linked product path.");
        return full;
    }
}
public sealed record VerifiedProduct(string Path, string EntryPoint, string Sha256, string? CommitSha)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public CheckoutSources? Sources { get; internal init; }
}
