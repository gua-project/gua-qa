using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Execution.Custom;
using Xunit;

namespace Gua.Execution.Tests;

public sealed class CustomProviderTests
{
    [Fact]
    public async Task OnlyHostRegisteredArgumentsReachTheTool()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var source = root.CreateSubdirectory("project with spaces").FullName;
            var products = Path.Combine(root.FullName, "products");
            File.WriteAllText(Path.Combine(source, "build fixture.proj"), """
                <Project DefaultTargets="Write">
                  <Target Name="Write">
                    <WriteLinesToFile File="$(GUA_BUILD_OUTPUT)/entry" Lines="$(Marker)" />
                  </Target>
                </Project>
                """);
            string dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../..",
                OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
            const string literal = "one & two | three";
            var registryPath = Path.Combine(root.FullName, "commands.json");
            var config = new { package = new { executable = dotnet, arguments = new[] {
                "msbuild", "build fixture.proj", "-p:Marker=" + literal }, entryPoint = "entry" } };
            File.WriteAllText(registryPath, JsonSerializer.Serialize(config));
            var registry = new LocalCommandRegistry(registryPath, products);
            Assert.Throws<KeyNotFoundException>(() => registry.Select("../package"));
            var sha = new string('a', 40);
            var product = await registry.Select("package").BuildAsync(source, sha, default);
            var verified = await product.VerifyAsync(products, default);
            Assert.Equal(sha, verified.CommitSha);
            Assert.Equal(literal, File.ReadAllText(verified.EntryPoint).TrimEnd());

            var untrusted = Path.Combine(source, "commands.json");
            File.Copy(registryPath, untrusted);
            await Assert.ThrowsAsync<InvalidDataException>(() => new LocalCommandRegistry(untrusted, products)
                .Select("package").BuildAsync(source, sha, default));
        }
        finally { root.Delete(true); }
    }

    private sealed class ArchiveHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("wrong digest")]
    [InlineData("missing entry")]
    [InlineData("outside entry")]
    public async Task AcquiresVerifiedArchiveWithoutBuild(string scenario)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var products = root.CreateSubdirectory("products").FullName;
            string tool = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "whoami.exe") : "/usr/bin/whoami";
            string entry = "game/" + Path.GetFileName(tool);
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            {
                zip.CreateEntryFromFile(tool, entry);
                using var data = new StreamWriter(zip.CreateEntry(scenario == "outside entry" ? "../outside" : "game/data").Open());
                data.Write("fixture");
            }
            var payload = bytes.ToArray();
            var digest = Convert.ToHexString(SHA256.HashData(payload));
            using var client = new HttpClient(new ArchiveHandler(payload));
            var provider = new CiArtifactProvider(client, new Uri("https://ci.example.test/build.zip"),
                scenario == "wrong digest" ? new string('0', 64) : digest, products,
                scenario == "missing entry" ? "missing" : entry);
            if (scenario != "valid")
            {
                if (scenario == "wrong digest") await Assert.ThrowsAsync<InvalidDataException>(() => provider.AcquireAsync(default));
                else await Assert.ThrowsAnyAsync<IOException>(() => provider.AcquireAsync(default));
                Assert.Empty(Directory.GetFileSystemEntries(products));
                Assert.False(File.Exists(Path.Combine(products, "outside")));
                return;
            }
            var host = new ExecutionHost(Path.Combine(root.FullName, "locks"), products);
            var dataText = await host.RunAsync(provider, new LocalProcessDevice(Guid.NewGuid()), new StartMode.Launch(),
                (context, ct) => File.ReadAllTextAsync(Path.Combine(context.Product.Path, "game/data"), ct),
                TimeSpan.FromSeconds(10));
            Assert.Equal("fixture", dataText);
        }
        finally { root.Delete(true); }
    }
}
