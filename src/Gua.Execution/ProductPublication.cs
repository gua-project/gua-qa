using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Gua.Execution;

internal static class ProductPublication
{
    internal static async Task<Product> CreateAsync(string root, string entryPoint, string? commitSha,
        Func<string, CancellationToken, Task> populate, CancellationToken token, string? checkout = null, string prefix = "product")
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(root) || (checkout != null && Product.IsWithin(checkout, root)))
            throw new ArgumentException("Expected an absolute product root outside the checkout.", nameof(root));
        if (commitSha != null && !Regex.IsMatch(commitSha, @"\A[0-9a-fA-F]{40}\z"))
            throw new ArgumentException("Invalid commit SHA.", nameof(commitSha));
        string name = prefix + "-" + Guid.NewGuid().ToString("N");
        string stage = Directory.CreateDirectory(Path.Combine(root, name + ".partial")).FullName;
        try
        {
            await populate(stage, token);
            string entry = Product.Resolve(stage, entryPoint);
            string digest;
            await using (var stream = File.OpenRead(entry))
            {
                if (stream.Length == 0) throw new InvalidDataException("Empty product entry point.");
                digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, Path.Combine(root, name));
            return new Product(name, Path.Combine(name, Path.GetRelativePath(stage, entry)), digest, commitSha);
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
        }
    }
}
