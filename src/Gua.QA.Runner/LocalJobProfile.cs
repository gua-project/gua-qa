using System.Text.RegularExpressions;
using Gua.Execution;
using Gua.Execution.Cloud;

namespace Gua.QA.Runner;

/// <summary>All execution settings, including the device and adapter, come from the local host.</summary>
public sealed record LocalJobProfile(string Project, string Id, ExecutionHost Host, IProductProvider Product,
    IDeviceProvider Device, StartMode Mode, TimeSpan Timeout,
    Func<JobAttempt, Gua.Execution.ExecutionContext, CancellationToken, Task<JobResult>> Adapter,
    bool AllowGitHubSource = false) : ICloudJobProfile
{
    public bool SupportsGitHubSource => AllowGitHubSource && Product is GitBuild build &&
        Regex.IsMatch(build.Repository, @"\Ahttps://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9_-][A-Za-z0-9_.-]*\z");

    public Func<JobAttempt, CancellationToken, Task<JobResult>>? Prepare(JobAssignment assignment)
    {
        var product = ResolveProduct(assignment);
        if (product == null) return null;
        return (attempt, ct) => Host.RunAsync(product, Device, Mode,
            (context, token) => Adapter(attempt, context, token), Timeout, ct);
    }

    private IProductProvider? ResolveProduct(JobAssignment assignment)
    {
        var product = Product;
        if (assignment.Trigger != null || assignment.Source != null)
        {
            if (assignment.Trigger != "automatic" || assignment.Source is not { } source ||
                !SupportsGitHubSource || Product is not GitBuild build || source.Ref != build.TrustedRef ||
                !Regex.IsMatch(source.CommitSha, @"\A[0-9a-fA-F]{40}\z")) return null;
            string repository = build.Repository["https://github.com/".Length..];
            if (repository.EndsWith(".git", StringComparison.Ordinal)) repository = repository[..^4];
            if (!repository.Equals(source.Repository, StringComparison.OrdinalIgnoreCase)) return null;
            product = build with { CommitSha = source.CommitSha };
        }
        return product;
    }
}
