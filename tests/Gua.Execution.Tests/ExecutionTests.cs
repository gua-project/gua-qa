using System.Diagnostics;
using System.Security.Cryptography;
using Xunit;

namespace Gua.Execution.Tests;

public sealed class ExecutionTests : IDisposable
{
    [Theory]
    [InlineData(@"C:\Users\dev\repo", @"c:\Users\dev\repo\tests\UI\MenuTests.cs", "tests/UI/MenuTests.cs")]
    [InlineData("/Users/dev/repo", "/Users/dev/repo/MenuTests.cs", "MenuTests.cs")]
    [InlineData("/home/dev/repo", "/home/dev/repo/tests/Integration/MenuTests.cs", "tests/Integration/MenuTests.cs")]
    [InlineData("/repo", "/repo-other/MenuTests.cs", null)]
    [InlineData("/repo", "/home/dev/MenuTests.cs", null)]
    [InlineData("/repo", "/repo/../MenuTests.cs", null)]
    [InlineData("/repo", "/repo/generated/MenuTests.cs", null)]
    [InlineData("/repo", "MenuTests.cs", null)]
    [InlineData("/repo", "tests/UI/MenuTests.cs", null)]
    public void ResolvesOnlyReportedCheckoutFiles(string root, string path, string? expected)
    {
        var sources = new CheckoutSources(root, ["MenuTests.cs", "tests/UI/MenuTests.cs", "tests/Integration/MenuTests.cs"]);
        Assert.Equal(expected, sources.Resolve(path));
    }

    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly Guid id = Guid.NewGuid();
    private Product Product()
    {
        File.WriteAllBytes(Path.Combine(root, "game"), [1, 2, 3]);
        return new("game", "game", Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3 })));
    }

    private sealed class Fake(Guid id, string fault) : IDeviceProvider, IDeviceSession
    {
        public Guid DeviceId => id;
        public List<string> Events { get; } = [];
        public IDeviceSession Open() { Events.Add("open"); return this; }
        public Task Step(string stage)
        {
            Events.Add(stage);
            if (fault == stage) throw new IOException(stage);
            return Task.CompletedTask;
        }
        public Task DeployAsync(VerifiedProduct product, CancellationToken token) => Step("deploy");
        public Task StartAsync(StartMode mode, VerifiedProduct product, CancellationToken token) => Step("start");
        public ValueTask DisposeAsync() => new(Step("dispose"));
    }

    [Theory]
    [InlineData("deploy", "open deploy dispose")]
    [InlineData("start", "open deploy start dispose")]
    [InlineData("adapter", "open deploy start adapter dispose")]
    [InlineData("dispose", "open deploy start adapter dispose")]
    [InlineData("", "open deploy start adapter dispose")]
    public async Task LifecycleReleasesReservation(string fault, string events)
    {
        var fake = new Fake(id, fault);
        var host = new ExecutionHost(root, root);
        var result = host.RunAsync(new ExistingProduct(Product()), fake, new StartMode.Launch(), async (context, token) =>
        {
            Assert.Equal(id, context.DeviceId);
            Assert.Throws<IOException>(() => DeviceReservation.Acquire(root, id));
            using var other = DeviceReservation.Acquire(root, Guid.NewGuid());
            await fake.Step("adapter");
            return 7;
        }, TimeSpan.FromSeconds(10));
        if (fault == "") Assert.Equal(7, await result);
        else await Assert.ThrowsAsync<IOException>(() => result);
        Assert.Equal(events, string.Join(" ", fake.Events));
        if (fault == "dispose")
            Assert.Throws<IOException>(() => DeviceReservation.Acquire(root, id));
        else
            DeviceReservation.Acquire(root, id).Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AttachCancellationAndTimeout(bool cancel)
    {
        var fake = new Fake(id, "");
        using var cts = new CancellationTokenSource();
        var timeout = TimeSpan.FromSeconds(cancel ? 10 : 1);
        var run = new ExecutionHost(root, root).RunAsync(new ExistingProduct(Product()), fake, new StartMode.Attach(42),
            async (_, token) =>
            {
                if (cancel) cts.Cancel();
                await Task.Delay(Timeout.Infinite, token);
                return 0;
            }, timeout, cts.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else await Assert.ThrowsAsync<TimeoutException>(() => run);
        Assert.Equal(["open", "start", "dispose"], fake.Events);
        using var again = DeviceReservation.Acquire(root, id);
    }

    [Fact]
    public async Task InvalidProductNeverOpensDevice()
    {
        var fake = new Fake(id, "");
        var product = Product();
        foreach (var invalid in new[] { product with { Sha256 = "bad" }, product with { EntryPoint = "../outside" } })
            await Assert.ThrowsAsync<InvalidDataException>(() => new ExecutionHost(root, root)
                .RunAsync(new ExistingProduct(invalid), fake, new StartMode.Launch(), (_, _) => Task.FromResult(0), TimeSpan.FromMinutes(1)));
        Assert.Empty(fake.Events);
    }

    [Fact]
    public async Task LocalAttachLeavesExistingProcessRunning()
    {
        using var current = Process.GetCurrentProcess();
        string entry = current.MainModule!.FileName!;
        var name = Path.GetFileName(entry);
        using var stream = File.OpenRead(entry);
        var product = new Product(name, name, Convert.ToHexString(await SHA256.HashDataAsync(stream)));
        var host = new ExecutionHost(root, Path.GetDirectoryName(entry)!);
        Assert.True(await host.RunAsync(new ExistingProduct(product), new LocalProcessDevice(id),
            new StartMode.Attach(current.Id), (_, _) => Task.FromResult(true), TimeSpan.FromSeconds(10)));
        Assert.False(current.HasExited);
    }

    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task FailedAdapterStopsOwnedProcess()
    {
        var windows = OperatingSystem.IsWindows();
        var file = windows ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") : "/bin/sleep";
        if (OperatingSystem.IsLinux())
        {
            // Ubuntu can provide sleep as a symlink to a multicall binary.
            // Stage its bytes as a regular product and preserve the dispatch name.
            var staged = Path.Combine(root, "sleep");
            File.Copy(file, staged);
            File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            file = staged;
        }
        var name = Path.GetFileName(file);
        using var stream = File.OpenRead(file);
        var product = new Product(name, name, Convert.ToHexString(await SHA256.HashDataAsync(stream)));
        var provider = new LocalProcessDevice(id, windows ? ["-NoProfile", "-Command", "Start-Sleep 120"] : ["120"]);
        Process? observed = null;
        try
        {
            await Assert.ThrowsAsync<IOException>(() => new ExecutionHost(root, Path.GetDirectoryName(file)!)
                .RunAsync<int>(new ExistingProduct(product), provider, new StartMode.Launch(), (context, _) =>
                {
                    observed = Process.GetProcessById(((ILocalProcessSession)context.Session).ProcessId);
                    Assert.False(observed.HasExited);
                    throw new IOException("Adapter failed.");
                }, TimeSpan.FromSeconds(15)));
            Assert.True(observed!.HasExited);
        }
        finally { observed?.Dispose(); }
    }
}
