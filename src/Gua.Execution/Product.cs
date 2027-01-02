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
        var product = await InspectAsync(approvedRoot, ProductPath, EntryPoint, token);
        if (!product.Sha256.Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Product hash mismatch.");
        return new VerifiedProduct(product.Path, product.EntryPoint, product.Sha256, CommitSha) { Sources = Sources };
    }

    // Configuration tools can inspect the same paths without granting permission to launch.
    internal static async Task<(string Path, string EntryPoint, string Sha256)> InspectAsync(
        string approvedRoot, string productPath, string entryPoint, CancellationToken token)
    {
        string product = Resolve(approvedRoot, productPath);
        string entry = Resolve(approvedRoot, entryPoint);
        if (entry != product && !IsWithin(product, entry))
            throw new InvalidDataException("Entry point is outside the product.");
        await using var stream = File.OpenRead(entry);
        string digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
        return (product, entry, digest);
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
