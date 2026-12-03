using System.IO.Compression;
using System.Security.Cryptography;

namespace Gua.Execution.Custom;

/// <summary>Acquires an immutable CI ZIP using the host's configured HTTP client and archive digest.</summary>
public sealed record CiArtifactProvider(HttpClient Client, Uri Archive, string ArchiveSha256, string ProductRoot,
    string EntryPoint, string? CommitSha = null) : IProductProvider
{
    public Task<Product> AcquireAsync(CancellationToken token)
    {
        if (!Archive.IsAbsoluteUri || Archive.Scheme != Uri.UriSchemeHttps || Archive.UserInfo.Length != 0)
            throw new ArgumentException("Expected an HTTPS artifact URL.", nameof(Archive));
        if (ArchiveSha256.Length != 64 || !ArchiveSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("Expected the CI archive SHA-256.", nameof(ArchiveSha256));
        return ProductPublication.CreateAsync(ProductRoot, EntryPoint, CommitSha, async (stage, ct) =>
        {
            using var response = await Client.GetAsync(Archive, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var zip = new FileStream(stage + ".zip", FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await response.Content.CopyToAsync(zip, ct);
            zip.Position = 0;
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(zip, ct));
            if (!hash.Equals(ArchiveSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("CI archive hash mismatch.");
            zip.Position = 0;
            await ZipFile.ExtractToDirectoryAsync(zip, stage, ct);
        }, token);
    }
}
