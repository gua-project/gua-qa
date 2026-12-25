using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Gua.Cloud.Client;

public sealed class RunnerEndpoint
{
    public RunnerEndpoint(string origin, string project)
    {
        if (origin.Length > 512 ||
            !Regex.IsMatch(origin, @"\Ahttps://(?:[a-z0-9.-]+|\[[a-f0-9:.]+\])(?::[0-9]+)?/?\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Port < 1)
            throw new ArgumentException("Expected an HTTPS origin.", nameof(origin));
        if (!Regex.IsMatch(project, @"\A[A-Za-z0-9_-]{1,128}\z"))
            throw new ArgumentException("Invalid project identifier.", nameof(project));

        Project = project;
        string authority = uri.GetLeftPart(UriPartial.Authority);
        Root = new Uri($"{authority}/api/v1/projects/{project}/runner/");
        // Both names must match Playtest during the migration.
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{authority}/{project}")));
        CredentialTarget = $"Gua.Playtest/CloudRunner/{hash}";
        LockName = hash + ".token.lock";
    }

    public string Project { get; }
    public string CredentialTarget { get; }
    public string RegistrationKey(string? runnerId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CredentialTarget + "/" + runnerId)));
    internal Uri Root { get; }
    internal string LockName { get; }
}
