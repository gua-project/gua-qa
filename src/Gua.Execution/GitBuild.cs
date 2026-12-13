using System.Text.RegularExpressions;

namespace Gua.Execution;

// Repository and trusted ref are supplied by the host profile. The checkout is
// private to this build. Providers must publish products outside the checkout.
public sealed record GitBuild(string Repository, string TrustedRef, string CommitSha, string ScratchRoot,
    IBuildProvider Provider) : IProductProvider
{
    public bool CaptureSourceFiles { get; init; }

    public async Task<Product> AcquireAsync(CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(ScratchRoot) || !Regex.IsMatch(CommitSha, @"\A[0-9a-fA-F]{40}\z") ||
            !(TrustedRef.StartsWith("refs/heads/", StringComparison.Ordinal) || TrustedRef.StartsWith("refs/tags/", StringComparison.Ordinal)))
            throw new ArgumentException("Expected a fixed commit and an approved branch or tag.");
        if (!Path.IsPathFullyQualified(Repository) &&
            !Regex.IsMatch(Repository, @"\Ahttps://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9_-][A-Za-z0-9_.-]*\z"))
            throw new ArgumentException("Expected a local repository or GitHub HTTPS URL.");

        Directory.CreateDirectory(ScratchRoot);
        string stage = Directory.CreateDirectory(Path.Combine(ScratchRoot, "checkout-" + Guid.NewGuid().ToString("N"))).FullName;
        Task Git(params string[] args) => ToolProcess.RunAsync("git", args, token, stage);
        try
        {
            await Git("check-ref-format", TrustedRef);
            await Git("init", "--quiet", "--template=");
            await Git("fetch", "--no-tags", "--no-recurse-submodules", "--", Repository, TrustedRef);
            // A branch ref accepts only a commit object, never an annotated tag object.
            await Git("update-ref", "refs/heads/verified-build", CommitSha);
            await Git("merge-base", "--is-ancestor", CommitSha, "FETCH_HEAD");
            await Git("checkout", "--quiet", "--detach", CommitSha);
            var sources = CaptureSourceFiles ? await CheckoutSources.ReadAsync(stage, CommitSha, token) : null;
            var product = await Provider.BuildAsync(stage, CommitSha, token);
            if (product.CommitSha != null && !product.CommitSha.Equals(CommitSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Build returned a different commit.");
            return product with { CommitSha = CommitSha, Sources = sources };
        }
        finally
        {
            // Git object files can be read-only on Windows.
            if (OperatingSystem.IsWindows() && Directory.Exists(Path.Combine(stage, ".git")) &&
                !File.GetAttributes(Path.Combine(stage, ".git")).HasFlag(FileAttributes.ReparsePoint))
                foreach (var file in Directory.EnumerateFiles(Path.Combine(stage, ".git"), "*",
                    new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    File.SetAttributes(file, FileAttributes.Normal);
            // On Windows a Unity build worker can briefly retain its working directory
            // after the editor exits. Finish cleanup even if the run was cancelled.
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Delete(stage, true); break; }
                catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 32 && attempt < 40)
                {
                    await Task.Delay(250);
                }
            }
        }
    }
}
