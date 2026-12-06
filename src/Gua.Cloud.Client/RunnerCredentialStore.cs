namespace Gua.Cloud.Client;

public abstract class RunnerCredentialStore : IRunnerCredentialSource
{
    public static RunnerCredentialStore ForCurrentUser() =>
        OperatingSystem.IsMacOS() ? new MacRunnerCredentials() : new WindowsRunnerCredentials();

    public abstract void Store(RunnerEndpoint endpoint, ReadOnlySpan<byte> secret);
    public abstract byte[] Read(RunnerEndpoint endpoint);
    public abstract void Forget(RunnerEndpoint endpoint);

    internal static void Validate(ReadOnlySpan<byte> secret)
    {
        if (secret.Length is 0 or > 2560 || secret.ContainsAnyExceptInRange((byte)33, (byte)126))
            throw new InvalidDataException("Invalid runner credential.");
    }
}
