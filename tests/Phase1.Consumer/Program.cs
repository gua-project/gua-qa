using System.Security.Cryptography;
using Gua.Cloud.Client;
using Gua.Execution;
using Gua.Execution.Cloud;
using Gua.Execution.Custom;
using Gua.Execution.Godot;
using Gua.Execution.Unity;
using Gua.QA.Runner;

if (args is ["lan", var endpoint])
{
    var key = Convert.FromHexString(Console.ReadLine() ?? throw new IOException("Expected disposable key on stdin."));
    if (key.Length != 32) throw new InvalidDataException("Expected a 32-byte fixture key.");
    try
    {
        var device = new RuntimeDevice(Guid.NewGuid(), endpoint, true, "phase1", "fixture/key");
        using var connection = await RuntimeConnection.ConnectAsync(device, new FixtureKeys(key), default);
        try
        {
            using var wrong = await RuntimeConnection.ConnectAsync(device with { ExpectedBuild = "other" }, new FixtureKeys(key), default);
            throw new Exception("Wrong runtime build was accepted.");
        }
        catch (InvalidDataException) { }
        try
        {
            using var rejected = await RuntimeConnection.ConnectAsync(device, new FixtureKeys(RandomNumberGenerator.GetBytes(32)), default);
            throw new Exception("Wrong runtime key was accepted.");
        }
        catch (InvalidDataException) { }
        Console.WriteLine("Runtime authenticated; mismatched build and wrong key rejected.");
    }
    finally { CryptographicOperations.ZeroMemory(key); }
    return;
}

// Use the real dotnet host as a short-lived, already-built product.
if (args is not [var executable]) throw new ArgumentException("Expected the installed dotnet executable.");
var root = Directory.CreateTempSubdirectory();
try
{
    var file = new FileInfo(executable);
    await using var stream = file.OpenRead();
    var product = new Product(file.Name, file.Name, Convert.ToHexString(await SHA256.HashDataAsync(stream)));
    var device = new LocalProcessDevice(Guid.NewGuid(), "--list-sdks");
    var profile = new LocalJobProfile("local", "smoke", new ExecutionHost(root.FullName, file.DirectoryName!),
        new ExistingProduct(product), device, new StartMode.Launch(), TimeSpan.FromSeconds(30),
        async (_, ctx, ct) => new JobResult(await ((ILaunchedProcessSession)ctx.Session).WaitForExitAsync(ct)));
    var assignment = new JobAssignment("local", "local", profile.Id);
    var result = await profile.Prepare(assignment)!(new(assignment, Guid.NewGuid().ToString("N")), default);
    if (result.ExitCode != 0 || root.EnumerateFileSystemInfos().Any()) throw new Exception("Run or cleanup failed.");
    Type[] surfaces = [typeof(RunnerCloudClient), typeof(CloudJobWorker), typeof(GodotWindowsBuildProvider),
        typeof(UnityBuildProvider), typeof(LocalCommandRegistry), typeof(CiArtifactProvider)];
    Console.WriteLine(string.Join(", ", surfaces.Select(type => type.Name)));
}
finally { root.Delete(true); }

sealed class FixtureKeys(byte[] key) : IRuntimeKeyStore
{
    public Task<byte[]> ReadAsync(string reference, CancellationToken token) =>
        Task.FromResult(System.Text.Encoding.ASCII.GetBytes(Convert.ToHexString(key).ToLowerInvariant()));
}
