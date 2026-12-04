using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace Gua.Execution.Tests;

public sealed class RuntimeTests
{
    private sealed class Keys : IRuntimeKeyStore
    {
        public Task<byte[]> ReadAsync(string reference, CancellationToken token)
        {
            Assert.Equal("device/key", reference);
            return Task.FromResult(Encoding.ASCII.GetBytes(new string('a', 64)));
        }
    }

    [Fact]
    public async Task LaunchWaitsForTheListenerButChecksTheBuildOnceConnected()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.UseWebSockets();
        // Exceed the HTTP transport's automatic retries before allowing the upgrade.
        const int unavailableRequests = 5;
        int requests = 0, authenticated = 0;
        app.Run(async context =>
        {
            if (Interlocked.Increment(ref requests) <= unavailableRequests)
            {
                context.Abort();
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var bytes = new byte[1024];
            await socket.ReceiveAsync(bytes.AsMemory(), context.RequestAborted);
            Interlocked.Increment(ref authenticated);
            await socket.SendAsync("""{"type":"authenticated"}"""u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, context.RequestAborted);
            await socket.ReceiveAsync(bytes.AsMemory(), context.RequestAborted);
            await socket.SendAsync("""{"id":1,"ok":true,"result":{"nodes":[]}}"""u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, context.RequestAborted);
        });
        await app.StartAsync();
        var device = new RuntimeDevice(Guid.NewGuid(), app.Urls.Single().Replace("http://", "ws://"), true, "v1", "device/key");
        await Assert.ThrowsAsync<InvalidDataException>(() => RuntimeConnection.ConnectAsync(device, new Keys(), true, default));
        Assert.Equal(unavailableRequests + 1, requests);
        Assert.Equal(1, authenticated);
    }

    [Fact]
    public async Task RegistrationProbesBuildBeforeAtomicReplacement()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.UseWebSockets();
        app.Run(async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            async Task<string> Read()
            {
                var buffer = new byte[1024];
                var frame = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
                return Encoding.UTF8.GetString(buffer, 0, frame.Count);
            }
            Task Send(string text) => socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(),
                WebSocketMessageType.Text, true, context.RequestAborted).AsTask();
            Assert.Equal(new string('a', 64), await Read());
            await Send("""{"type":"authenticated"}""");
            Assert.Contains("get_ui_tree", await Read());
            await Send("""{"id":1,"ok":true,"result":{"nodes":[{"id":"playtest-build.v1"}]}}""");
        });
        await app.StartAsync();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var device = new RuntimeDevice(Guid.NewGuid(), app.Urls.Single().Replace("http://", "ws://"), true, "v1", "device/key");
            var registry = new DeviceRegistry(root.FullName, new Keys());
            await registry.RegisterAsync("phone", device, false, default);
            var tablet = device with { DeviceId = Guid.NewGuid() };
            await registry.RegisterAsync("tablet", tablet, false, default);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                registry.RegisterAsync("phone", device with { ExpectedBuild = "v2" }, true, default));
            Assert.Equal(device, registry.Load("phone"));
            Assert.Equal(tablet, registry.Load("tablet"));
            Assert.DoesNotContain(new string('a', 64), await File.ReadAllTextAsync(Path.Combine(root.FullName, "phone.json")));
            await Assert.ThrowsAsync<ArgumentException>(() => RuntimeConnection.ConnectAsync(
                device with { TrustedIsolatedLan = false }, new Keys(), default));
        }
        finally { root.Delete(true); }
    }
}
