using System.Diagnostics;
using Xunit;

namespace Gua.Execution.Tests;

public sealed class BuildTests
{
    private sealed class Builder : IBuildProvider
    {
        public async Task<Product> BuildAsync(string sourceDirectory, string commitSha, CancellationToken token)
        {
            Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(sourceDirectory, "version"), token));
            return new("game", "game", "hash");
        }
    }

    [Fact]
    public async Task BuildsPinnedAncestorAndCleansCheckoutOnFetchFailure()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var repo = root.CreateSubdirectory("repo").FullName;
            var scratch = root.CreateSubdirectory("scratch").FullName;
            async Task<string> Git(params string[] args)
            {
                var start = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var child = Process.Start(start)!;
                var output = await child.StandardOutput.ReadToEndAsync();
                await child.WaitForExitAsync();
                Assert.Equal(0, child.ExitCode);
                return output.Trim();
            }
            await Git("init", "-b", "main");
            await Git("config", "user.name", "test");
            await Git("config", "user.email", "test@localhost");
            await File.WriteAllTextAsync(Path.Combine(repo, "version"), "first");
            await Git("add", "version");
            await Git("commit", "-m", "first");
            var sha = await Git("rev-parse", "HEAD");
            await File.WriteAllTextAsync(Path.Combine(repo, "version"), "second");
            await Git("commit", "-am", "second");
            var source = new GitBuild(repo, "refs/heads/main", sha, scratch, new Builder());
            Assert.Equal(sha, (await source.AcquireAsync(default)).CommitSha);
            Assert.Empty(Directory.GetFileSystemEntries(scratch));
            await Assert.ThrowsAsync<IOException>(() => (source with { TrustedRef = "refs/heads/missing" }).AcquireAsync(default));
            Assert.Empty(Directory.GetFileSystemEntries(scratch));
        }
        finally
        {
            foreach (var file in root.EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
            root.Delete(true);
        }
    }
}
