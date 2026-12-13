using System.Diagnostics;
using System.Text;

namespace Gua.Execution;

// The checkout is gone by the time a test reports its source locations.
public sealed class CheckoutSources
{
    private readonly string prefix;
    private readonly HashSet<string> files;

    internal CheckoutSources(string root, IEnumerable<string> paths)
    {
        prefix = root.Replace('\\', '/').TrimEnd('/') + "/";
        files = new(paths, StringComparer.Ordinal);
    }

    public string? Resolve(string path)
    {
        var normalized = path.Replace('\\', '/');
        var comparison = prefix.Length >= 3 && prefix[1..3] == ":/"
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!normalized.StartsWith(prefix, comparison)) return null;
        var relative = normalized[prefix.Length..];
        if (relative.Length is 0 or > 1024 || relative.Contains(':') || relative.Any(char.IsControl) ||
            relative.Split('/').Any(part => part is "" or "." or ".." or "~")) return null;
        return files.Contains(relative) ? relative : null;
    }

    internal static async Task<CheckoutSources?> ReadAsync(string root, string commit, CancellationToken token)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8, ArgumentList = { "ls-tree", "-rz", commit }
        };
        try
        {
            using var process = Process.Start(start);
            if (process == null) return null;
            string output;
            try
            {
                output = await process.StandardOutput.ReadToEndAsync(token);
                await process.WaitForExitAsync(token);
            }
            catch (OperationCanceledException) { await ToolProcess.StopAsync(process); throw; }
            if (process.ExitCode != 0) return null;
            // Keep regular Git blobs only. Symlinks and submodules cannot identify a source line.
            return new(root, output.Split('\0').Where(row => row.StartsWith("100", StringComparison.Ordinal))
                .Select(row => row[(row.IndexOf('\t') + 1)..])
                .Where(path => !path.Contains('\uFFFD') && !path.Contains('\\')));
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }
}
